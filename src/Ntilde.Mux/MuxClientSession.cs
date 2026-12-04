using Ntilde.Mux.Contracts;
using Ntilde.Pty;
using Ntilde.Replay;
using Ntilde.VT;

namespace Ntilde.Mux;

/// <summary>
/// A pane's view of a multiplexed session. The pane keeps its own parser and buffer: restore on
/// <see cref="SnapshotReceived"/>, parse <see cref="OutputBytesReceived"/>, resize on
/// <see cref="StreamResize"/> - exactly where the event sits in the stream, never ahead of it
/// (<see cref="OrdersResizeInStream"/>). Device queries are answered by the mux
/// (<see cref="AnswersDeviceQueries"/>).
/// </summary>
/// <remarks>
/// <b>Which thread raises what.</b> The stream events - <see cref="SnapshotReceived"/>,
/// <see cref="OnOutputReceived"/>, <see cref="StreamResize"/>, <see cref="OnExit"/> and
/// <see cref="Faulted"/> - and the session events <see cref="SessionChanged"/> and
/// <see cref="KilledElsewhere"/> are raised on the owning <see cref="MuxClient"/>'s reader thread, one
/// at a time and strictly in frame order. <see cref="Disconnected"/> is NOT confined to it: it fires on
/// whichever thread notices the connection ending first - the reader thread (end of stream, a
/// protocol error, a throwing handler), the sender thread (a failed write), or the thread that calls
/// <see cref="MuxClient.Dispose"/> - and
/// it can therefore run concurrently with a stream event still in progress on the reader thread.
/// A handler that touches UI state or the pane's buffer must marshal for <see cref="Disconnected"/>
/// even if it relies on the reader thread's ordering for everything else. It is raised at most once.
/// </remarks>
public sealed class MuxClientSession : ITerminalSession, ITerminalSessionCapabilities, ITerminalByteInput
{
    /// <summary>Daemon retention/attach limits; absent on legacy peers.</summary>
    public MuxHistoryLimits? HistoryLimits => _client.HistoryLimits;

    private const int MaxIncompleteUtf8Bytes = 3;
    private static readonly long SessionInfoMaxAgeMs = 1000;

    private readonly MuxClient _client;
    private Utf8ChunkDecoder _decoder = new();
    private char[] _chars = new char[Utf8ChunkDecoder.GetMaxCharCount(4096)];
    private long _expectedOffset = -1;   // next raw offset this session accepts; -1 = not attached
    private long _deliveredOffset;       // advanced after handlers return (what tests wait on)
    private long _attachedSeq = -1;
    private MuxPresentation? _presentation;
    private int _exited;
    private int _exitCode;
    private int _exitNotified;
    private int _faulted;
    private int _hasActiveChildren;
    private long _sessionInfoAtMs = long.MinValue / 2;
    private int _sessionInfoInFlight;
    private int _recording;
    private readonly object _recordingGate = new();
    private Guid _activeRecordingId;
    private readonly HashSet<Guid> _startedRecordingIds = new();
    private readonly Queue<Guid> _startedRecordingOrder = new();
    // Only the latest pending start can publish state. Retain its observed failures until acknowledgement.
    private readonly Dictionary<Guid, RecordingFailure> _pendingRecordingFailures = new();
    private bool _recordingStartPending;
    private bool _pendingRecordingFailuresOverflowed;
    private int _recordingGeneration; // bumped by every Start/Stop; guarded by _recordingGate
    private int _flightRecording;
    private int _disposed;
    private SharingState _sharing = SharingState.Unknown; // replaced whole, so a reader never sees a mix of two updates
    private int _killedElsewhere;
    private int _kittyKeyboardSupportedFlags = 1;
    private int _modifyOtherKeysSupported = 1;

    /// <summary>Delivery thread, before subsequent output: the daemon changed its SIXEL layout metrics.</summary>
    public event Action<float, float>? SixelCellSizeChanged;

    internal void DeliverSixelCellSize(float width, float height)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0)
            throw new InvalidDataException("Invalid SIXEL cell metrics in mux notification.");
        if (Volatile.Read(ref _faulted) != 0) return;
        try { SixelCellSizeChanged?.Invoke(width, height); }
        catch (Exception ex)
        {
            // Geometry is stream-critical: continuing after a failed application would silently
            // desynchronise this pane. Stop this session, while leaving sibling sessions connected.
            _client.SafeLog($"[MuxClient] SIXEL metric delivery for session {Id} failed: {ex}");
            try { DeliverFaulted("SIXEL metric delivery failed."); }
            catch (Exception fault) { _client.SafeLog($"[MuxClient] a Faulted handler of session {Id} threw: {fault}"); }
            finally { Detach(userDetached: false); }
        }
    }

    public int KittyKeyboardSupportedFlags => Volatile.Read(ref _kittyKeyboardSupportedFlags);

    /// <summary>
    /// The daemon's modifyOtherKeys ceiling for this session (#829): false while an interactive
    /// client that cannot encode it is attached. True until a daemon says otherwise, since an older
    /// daemon never gates it.
    /// </summary>
    public bool ModifyOtherKeysSupported => Volatile.Read(ref _modifyOtherKeysSupported) != 0;

    internal MuxClientSession(MuxClient client, Guid sessionId, string shellCommand, string? shellArguments, MuxAttachMode attachMode = MuxAttachMode.Shared,
        int requiredSixelRasterPolicy = 0, int requiredImagePolicy = 0)
    {
        SixelPolicyAdmission.RequireClient(requiredSixelRasterPolicy, client.MaxSixelRasterPolicy);
        ImagePolicyAdmission.Policy.RequireClient(requiredImagePolicy, client.MaxImagePolicy);
        RequiredSixelRasterPolicy = requiredSixelRasterPolicy;
        RequiredImagePolicy = requiredImagePolicy;
        _client = client;
        Id = sessionId;
        ShellCommand = shellCommand;
        ShellArguments = shellArguments;
        AttachMode = attachMode;
    }

    /// <summary>The mode <see cref="AttachAsync(int, MuxPresentation, CancellationToken)"/> uses (chosen by whoever opened the session).</summary>
    public MuxAttachMode AttachMode { get; }
    /// <summary>The policy this opened session requires across every attach attempt.</summary>
    public int RequiredSixelRasterPolicy { get; }
    /// <summary>
    /// The session's image policy (#838), required on every attach. Each parser of this session's output is
    /// configured with it (<see cref="PersistentImagePolicy.Apply"/>), as the daemon's is.
    /// </summary>
    public int RequiredImagePolicy { get; }

    /// <summary>True when the connection negotiated v2 sharing and kill events; explicit keyboard capability updates also work on v1.</summary>
    public bool SupportsSessionEvents => _client.ProtocolVersion >= MuxProtocol.SessionEventsVersion;

    /// <summary>
    /// Clients attached to the session (this one included), from the last sessionChanged; null = unknown.
    /// Always null on v1, where nothing would keep a cached count current: use the value
    /// <see cref="RefreshSharingAsync"/> returns instead.
    /// </summary>
    public int? AttachedClients
    {
        get
        {
            int n = Volatile.Read(ref _sharing).AttachedClients;
            return n < 0 ? null : n;
        }
    }

    /// <summary>
    /// <see cref="AttachedClients"/> without the read-only observers, from the last sessionChanged;
    /// null = unknown (v1, or a daemon that does not send it).
    /// </summary>
    public int? InteractiveClients
    {
        get
        {
            int n = Volatile.Read(ref _sharing).InteractiveClients;
            return n < 0 ? null : n;
        }
    }

    /// <summary>
    /// Other clients that can type into the session: what every GUI consumer (badge, close decisions)
    /// counts. <see cref="InteractiveClients"/> minus this one when known, else <see cref="AttachedClients"/>
    /// minus this one (an older daemon cannot tell observers apart); floored at 0; null when both are unknown.
    /// </summary>
    public int? InteractiveOthers
    {
        get
        {
            SharingState s = Volatile.Read(ref _sharing);
            int n = s.InteractiveClients >= 0 ? s.InteractiveClients : s.AttachedClients;
            return n < 0 ? null : Math.Max(0, n - 1);
        }
    }

    /// <summary>From the last sessionChanged (v2) or <see cref="RefreshSharingAsync"/> (v1); null = unknown.</summary>
    public string? Title => Volatile.Read(ref _sharing).Title;

    /// <summary>From the last sessionChanged (v2) or <see cref="RefreshSharingAsync"/> (v1); null = unknown.</summary>
    public string? Cwd => Volatile.Read(ref _sharing).Cwd;

    /// <summary>Set, before <see cref="OnExit"/> fires, when another client killed the session (v2).</summary>
    public bool WasKilledElsewhere => Volatile.Read(ref _killedElsewhere) != 0;

    /// <summary>Delivery thread: keyboard capabilities, or v2 sharing facts (<see cref="AttachedClients"/>, <see cref="Title"/>, <see cref="Cwd"/>), changed.</summary>
    public event Action? SessionChanged;

    /// <summary>Delivery thread, before <see cref="OnExit"/>: another client killed the session; the argument is its client kind.</summary>
    public event Action<string>? KilledElsewhere;

    public Guid Id { get; }
    public string ShellCommand { get; }
    public string? ShellArguments { get; }
    public bool AnswersDeviceQueries => true;
    public bool OrdersResizeInStream => true;
    public bool ForceConPtyFiltering => _client.ForceConPtyFiltering;
    public bool IsAttached => Interlocked.Read(ref _expectedOffset) >= 0;

    /// <summary>False once the connection to the daemon is gone; the session may still be running there.</summary>
    public bool IsConnected => _client.IsConnected;
    public long AttachedSeq => Interlocked.Read(ref _attachedSeq);

    /// <summary>Raw stream offset whose effects have been delivered to every handler.</summary>
    public long StreamPosition => Interlocked.Read(ref _deliveredOffset);

    internal int LastSnapshotByteCount { get; private set; }

    /// <summary>
    /// Test seam: runs inside DeliverSnapshot between its disposed check and the moment the attached
    /// offset is published - the window a concurrent Dispose or disconnect can land in.
    /// </summary>
    internal Action? BeforeSnapshotPublishedForTest { get; set; }

    /// <summary>Test seam: runs right after the attached offset is published, before SnapshotReceived.</summary>
    internal Action? AfterSnapshotPublishedForTest { get; set; }

    public event Action<TerminalStateSnapshot>? SnapshotReceived;
    public event Action<string>? OnOutputReceived;

    /// <summary>Original output for downstream terminal parsers, on the delivery thread.</summary>
    public event Action<ReadOnlySpan<byte>>? OutputBytesReceived;
    public event Action<int, int>? StreamResize;
    public event Action<int>? OnExit;
    public event Action<string?>? Disconnected;

    /// <summary>
    /// The mux's parser for this session failed: its stream has ended and the server has dropped
    /// this subscription (the connection and every other session carry on). The child may still be
    /// running, but nothing more will be delivered for it; the argument is a human-readable reason.
    /// </summary>
    public event Action<string>? Faulted;

    /// <summary>True once <see cref="Faulted"/> has been raised.</summary>
    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;

    /// <summary>Attaches with <see cref="AttachMode"/>. Returns the snapshot's <c>StreamSeq</c>; <see cref="SnapshotReceived"/> has fired by then.</summary>
    public Task<long> AttachAsync(int maxScrollbackRows, MuxPresentation presentation, CancellationToken cancellationToken = default) =>
        AttachAsync(AttachMode, maxScrollbackRows, presentation, cancellationToken);

    /// <summary>
    /// Attaches in <paramref name="mode"/>. <see cref="MuxAttachMode.IfUnattached"/> throws
    /// <see cref="MuxProtocolException"/> with <see cref="MuxErrorCodes.SessionAttached"/> when another
    /// interactive client holds the session. Any non-shared mode against a v1 daemon throws
    /// <see cref="MuxErrorCodes.VersionMismatch"/> without sending anything.
    /// </summary>
    public Task<long> AttachAsync(MuxAttachMode mode, int maxScrollbackRows, MuxPresentation presentation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _presentation = presentation;
        return _client.AttachAsync(this, mode, maxScrollbackRows, presentation, cancellationToken);
    }

    /// <summary>
    /// Reads the interactive client count (this one included) from <c>listSessions</c>, which a v1 daemon
    /// answers too: the close confirmation's source of truth. On v1, which cannot tell read-only
    /// observers apart, that is the attached count. Returns null when the session is no longer listed. On v1 it
    /// also refreshes <see cref="Title"/> and <see cref="Cwd"/>, never <see cref="AttachedClients"/>
    /// (which stays unknown there). On v2 it changes nothing: this reply completes on the thread pool
    /// and could overwrite a newer sessionChanged the delivery thread has already applied.
    /// </summary>
    public async Task<int?> RefreshSharingAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SessionSummary> sessions = await _client.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        SessionSummary? me = sessions.FirstOrDefault(s => s.SessionId == Id);
        if (me is null) return null;
        if (!SupportsSessionEvents && Volatile.Read(ref _disposed) == 0)
        {
            Volatile.Write(ref _sharing, SharingState.Unknown with { Title = me.Title, Cwd = me.Cwd });
        }

        // v2 reports who can type (InteractiveClients is omitted when 0); v1 cannot tell observers apart.
        return SupportsSessionEvents ? me.InteractiveClients : me.AttachedClients;
    }

    public bool SupportsByteInput => _client.SupportsByteInput;

    public bool TrySendInputBytes(ReadOnlyMemory<byte> input)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        return _client.TrySendInputBytes(Id, input);
    }

    public void SendInput(string input) => SendInput(input, keyboardText: false);

    /// <summary>Sends committed keyboard text so the daemon can apply Send/Receive Mode.</summary>
    public void SendKeyboardText(string text) => SendInput(text, keyboardText: true);

    private void SendInput(string text, bool keyboardText)
    {
        if (string.IsNullOrEmpty(text) || Volatile.Read(ref _disposed) != 0) return;
        _client.SendInput(Id, text, keyboardText);
    }

    /// <summary>Requests a resize. Does not raise <see cref="StreamResize"/>: that comes back in-stream.</summary>
    public void Resize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0 || Volatile.Read(ref _disposed) != 0) return;
        MuxPresentation? presentation = _presentation is { } current ? current with { Cols = cols, Rows = rows } : null;
        if (presentation is not null) _presentation = presentation;
        _client.SendResize(Id, cols, rows, presentation);
    }

    /// <summary>Pushes new cell metrics / colours (theme or font change). Latest client wins.</summary>
    public void UpdatePresentation(MuxPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        _presentation = presentation;
        _client.SendResize(Id, presentation.Cols, presentation.Rows, presentation);
    }

    /// <summary>
    /// Applies presentation settings while preserving the daemon's current size. Legacy daemons
    /// use their existing combined presentation/resize request when they do not advertise support.
    /// </summary>
    public void UpdatePresentationSettings(MuxPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        _presentation = presentation;
        _client.SendResize(Id, presentation.Cols, presentation.Rows, presentation, _client.SupportsPresentationOnly);
    }

    public bool IsProcessRunning => Volatile.Read(ref _exited) == 0;
    public int? ExitCode => Volatile.Read(ref _exited) != 0 ? Volatile.Read(ref _exitCode) : null;

    /// <summary>The last probed value; a stale read kicks off a refresh and returns immediately.</summary>
    public bool HasActiveChildProcesses
    {
        get
        {
            RefreshSessionInfoIfStale();
            return Volatile.Read(ref _hasActiveChildren) != 0;
        }
    }

    public async Task<SessionInfoResult> RefreshSessionInfoAsync(CancellationToken cancellationToken = default)
    {
        SessionInfoResult info = await _client.GetSessionInfoAsync(Id, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _hasActiveChildren, info.HasActiveChildProcesses ? 1 : 0);
        Interlocked.Exchange(ref _sessionInfoAtMs, Environment.TickCount64);
        return info;
    }

    public Guid RecordingId { get { lock (_recordingGate) return _activeRecordingId; } }

    public bool IsRecording => Volatile.Read(ref _recording) != 0;

    /// <summary>
    /// The path is on the mux's machine (the same one, in Phase 1-3). Returns at once; <see cref="IsRecording"/>
    /// turns true only when the server confirms the recorder started, so a path it cannot open (disk
    /// full, access denied) never shows as an active recording.
    /// </summary>
    public event Action<RecordingFailure>? RecordingFailed;

    public void StartRecording(string filePath) => _ = ObserveRecordingRequestAsync(StartRecordingAsync(filePath));
    public void StopRecording() => _ = ObserveRecordingRequestAsync(StopRecordingAsync());

    private async Task ObserveRecordingRequestAsync(Task request)
    {
        try { await request.ConfigureAwait(false); }
        catch (Exception ex)
        {
            PublishRecordingFailure(ex is RecordingException recording ? recording.Failure : new RecordingFailure(RecordingFailureKind.Write, ex.Message));
        }
    }

    public async Task StartRecordingAsync(string filePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        int generation;
        lock (_recordingGate)
        {
            generation = ++_recordingGeneration;
            _pendingRecordingFailures.Clear();
            _pendingRecordingFailuresOverflowed = false;
            _recordingStartPending = true;
        }
        try
        {
            StartRecordingResult result = await AwaitRecordingRequestAsync(_client.RequestAsync(MuxMethods.StartRecording, new StartRecordingParams { SessionId = Id, Path = filePath },
                MuxJsonContext.Default.StartRecordingParams, MuxJsonContext.Default.StartRecordingResult, CancellationToken.None)).ConfigureAwait(false);
            lock (_recordingGate)
            {
                if (_recordingGeneration != generation) return;
                if (_pendingRecordingFailures.TryGetValue(result.RecordingId, out RecordingFailure? failure))
                    throw new RecordingException(failure);
                // Bound notification bookkeeping as well. Refuse an uncertain success rather than forget a fault.
                if (_pendingRecordingFailuresOverflowed)
                    throw new RecordingException(new RecordingFailure(RecordingFailureKind.Write, "Too many recording state changes while waiting for start confirmation."));
                _activeRecordingId = result.RecordingId;
                RememberRecordingId(result.RecordingId);
                Volatile.Write(ref _recording, 1);
            }
        }
        finally
        {
            lock (_recordingGate)
            {
                if (_recordingGeneration == generation)
                {
                    _recordingStartPending = false;
                    _pendingRecordingFailures.Clear();
                }
            }
        }
    }

    // Called under _recordingGate; bounded history permits late warnings without changing the active recorder.
    private void RememberRecordingId(Guid id)
    {
        if (id == Guid.Empty || !_startedRecordingIds.Add(id)) return;
        _startedRecordingOrder.Enqueue(id);
        if (_startedRecordingOrder.Count > 64) _startedRecordingIds.Remove(_startedRecordingOrder.Dequeue());
    }

    public async Task StopRecordingAsync()
    {
        lock (_recordingGate)
        {
            _recordingGeneration++;
            _recordingStartPending = false;
            _pendingRecordingFailures.Clear();
            Volatile.Write(ref _recording, 0);
        }
        await AwaitRecordingRequestAsync(_client.RequestAsync(MuxMethods.StopRecording, new SessionIdParams { SessionId = Id },
            MuxJsonContext.Default.SessionIdParams, MuxJsonContext.Default.MuxEmpty, CancellationToken.None)).ConfigureAwait(false);
    }

    private static async Task<T> AwaitRecordingRequestAsync<T>(Task<T> request)
    {
        try { return await request.ConfigureAwait(false); }
        catch (MuxProtocolException ex) when (ex.Code is MuxErrorCodes.RecordingOpenFailed or MuxErrorCodes.RecordingWriteFailed
            or MuxErrorCodes.RecordingOverflow or MuxErrorCodes.RecordingFlushTimeout)
        {
            RecordingFailureKind kind = ex.Code switch
            {
                MuxErrorCodes.RecordingOpenFailed => RecordingFailureKind.Open,
                MuxErrorCodes.RecordingOverflow => RecordingFailureKind.Overflow,
                MuxErrorCodes.RecordingFlushTimeout => RecordingFailureKind.FlushTimeout,
                _ => RecordingFailureKind.Write
            };
            throw new RecordingException(new RecordingFailure(kind, ex.Message));
        }
    }

    internal void DeliverRecordingFailed(RecordingFailedNotification notification)
    {
        // Bound retained peer text before it enters the pending-start cache.
        string message = notification.Message ?? "Recording failed.";
        if (message.Length > 512)
        {
            int end = char.IsHighSurrogate(message[511]) ? 511 : 512;
            message = message[..end] + "…";
        }
        var failure = new RecordingFailure(Enum.TryParse<RecordingFailureKind>(notification.Kind, out var kind) ? kind : RecordingFailureKind.Write, message, notification.RecordingId);
        bool notify;
        lock (_recordingGate)
        {
            if (_recordingStartPending)
            {
                if (_pendingRecordingFailures.Count < 64 || _pendingRecordingFailures.ContainsKey(notification.RecordingId))
                    _pendingRecordingFailures[notification.RecordingId] = failure;
                else _pendingRecordingFailuresOverflowed = true;
            }
            bool active = _activeRecordingId == notification.RecordingId && Volatile.Read(ref _recording) != 0;
            bool known = _startedRecordingIds.Remove(notification.RecordingId);
            notify = active || known;
            if (active) Volatile.Write(ref _recording, 0);
        }
        if (notify) PublishRecordingFailure(failure);
    }

    private void PublishRecordingFailure(RecordingFailure failure)
    {
        if (RecordingFailed is not { } handlers) return;
        foreach (Action<RecordingFailure> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(failure); }
            catch (Exception ex) { _client.SafeLog($"[MuxClient] Recording failure observer: {ex.Message}"); }
        }
    }

    public bool IsFlightRecording => Volatile.Read(ref _flightRecording) != 0;

    public void EnableFlightRecording(long maxTotalBytes)
    {
        Volatile.Write(ref _flightRecording, 1);
        _client.PostRequest(MuxMethods.EnableFlightRecording, new EnableFlightRecordingParams { SessionId = Id, MaxBytes = maxTotalBytes },
            MuxJsonContext.Default.EnableFlightRecordingParams);
    }

    public void DisableFlightRecording()
    {
        // An unowned/disabled recorder needs no server action. In particular, closing a
        // not-yet-attached share must not wait behind its parser or clear another view's ring.
        if (Interlocked.Exchange(ref _flightRecording, 0) == 0) return;
        _client.PostRequest(MuxMethods.DisableFlightRecording, new SessionIdParams { SessionId = Id }, MuxJsonContext.Default.SessionIdParams);
    }

    public Task<ExportFlightResult> ExportFlightRecordingAsync(CancellationToken cancellationToken = default) =>
        _client.RequestAsync(MuxMethods.ExportFlight, new SessionIdParams { SessionId = Id },
            MuxJsonContext.Default.SessionIdParams, MuxJsonContext.Default.ExportFlightResult, cancellationToken);

    /// <summary>
    /// Synchronous by interface. Blocking is safe because responses complete on the reader thread
    /// with continuations forced asynchronous - which is also why calling it FROM a delivery handler
    /// (on that reader thread) would deadlock, and is refused.
    /// </summary>
    public bool TryExportFlightRecording(string filePath, out FlightExportInfo info)
    {
        if (_client.IsOnDeliveryThread)
        {
            throw new InvalidOperationException("TryExportFlightRecording cannot run on the mux delivery thread.");
        }

        try
        {
            ExportFlightResult result = ExportFlightRecordingAsync().GetAwaiter().GetResult();
            if (!result.Exported || result.Bytes is null)
            {
                info = default;
                return false;
            }

            File.WriteAllBytes(filePath, result.Bytes);
            info = new FlightExportInfo(result.EventCount, result.FirstEventMs, result.LastEventMs, result.TruncatedAtStart);
            return true;
        }
        catch (Exception ex) when (ex is IOException or MuxProtocolException or TimeoutException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Try-style, like the Rust and native-SSH implementations: an unwritable or malformed
            // local path, a dead connection or a timeout is "no export", never an exception at the
            // caller.
            info = default;
            return false;
        }
    }

    public Task KillAsync(CancellationToken cancellationToken = default) => _client.KillAsync(Id, cancellationToken);

    public void Kill() => _client.PostRequest(MuxMethods.Kill, new SessionIdParams { SessionId = Id }, MuxJsonContext.Default.SessionIdParams);

    /// <summary>
    /// Detaches, leaving the session running. <paramref name="userDetached"/> tells a v2 daemon the user
    /// chose to, so startup adoption leaves it alone (spec §7.7). A later Dispose is a no-op.
    /// </summary>
    public void Detach(bool userDetached)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Exchange(ref _expectedOffset, -1);
        _client.Detach(this, userDetached);
    }

    /// <summary>Detaches (an ordinary detach). The session keeps running in the mux; use <see cref="Kill"/> to end it.</summary>
    /// <remarks>
    /// Dispose does <b>not</b> wait for a delivery already in progress on the client's reader thread,
    /// so one <see cref="SnapshotReceived"/>, <see cref="OnOutputReceived"/> or
    /// <see cref="StreamResize"/> that had passed its checks may still run concurrently with, or
    /// just after, this call. Handlers must tolerate that (a pane checks its own torn-down flag).
    /// Waiting instead was considered and rejected: a handler that marshals synchronously to the UI
    /// thread, while the UI thread is the one calling Dispose, would deadlock - a hang traded for a
    /// harmless late event. What Dispose does guarantee: no new delivery starts after it returns, and
    /// the session never reports itself attached again.
    /// </remarks>
    public void Dispose() => Detach(userDetached: false);

    /// <summary>Test seam: how many DeliverSnapshot calls have returned (by any path).</summary>
    internal int DeliveryFinishedCountForTest => Volatile.Read(ref _deliveryFinishedCount);

    private int _deliveryFinishedCount;

    internal void DeliverSnapshot(long seq, TerminalStateSnapshot snapshot, int byteCount)
    {
        try
        {
            DeliverSnapshotCore(seq, snapshot, byteCount, resync: false);
        }
        finally
        {
            Interlocked.Increment(ref _deliveryFinishedCount);
        }
    }

    /// <summary>How many resync snapshots this session has adopted (<see cref="DeliverResync"/>): each one skipped output the daemon did not send.</summary>
    internal int ResyncCount => Volatile.Read(ref _resyncCount);

    private int _resyncCount;

    /// <summary>
    /// Delivery thread: the daemon stopped sending this session's output because this client fell behind, and
    /// <paramref name="snapshot"/> is where the session stands now. It replaces the state as an attach's snapshot does
    /// (<see cref="SnapshotReceived"/>), and the stream goes on from it. Only a session that follows the stream takes
    /// one: after a detach, a fault or a disconnect it is dropped, as output is. A resync never moves the stream back.
    /// </summary>
    internal void DeliverResync(long seq, TerminalStateSnapshot snapshot, int byteCount)
    {
        long expected = Interlocked.Read(ref _expectedOffset);
        if (expected < 0) return;
        if (seq < 0 || seq > long.MaxValue - MaxIncompleteUtf8Bytes || seq + (snapshot.DecoderTail?.Length ?? 0) < expected)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError,
                $"Session {Id}: resync at stream offset {seq}, behind the {expected} already delivered.");
        }

        DeliverSnapshotCore(seq, snapshot, byteCount, resync: true);
    }

    private void DeliverSnapshotCore(long seq, TerminalStateSnapshot snapshot, int byteCount, bool resync)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        SixelPolicyAdmission.RequireClientSession(snapshot.RequiredSixelRasterPolicy, RequiredSixelRasterPolicy, _client.MaxSixelRasterPolicy);
        if (seq != snapshot.StreamSeq)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, $"Snapshot frame says seq {seq}; its payload says {snapshot.StreamSeq}.");
        }

        if (snapshot.StreamSeq < 0)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, $"Snapshot StreamSeq {snapshot.StreamSeq} is negative.");
        }

        byte[] tail = snapshot.DecoderTail ?? [];
        if (tail.Length > MaxIncompleteUtf8Bytes)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, $"Decoder tail of {tail.Length} bytes cannot be an incomplete UTF-8 sequence.");
        }

        if (snapshot.StreamSeq > long.MaxValue - tail.Length)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError,
                $"Snapshot StreamSeq {snapshot.StreamSeq} plus a {tail.Length}-byte tail overflows a 64-bit stream offset.");
        }

        // Seed a fresh decoder with the pending bytes: they complete with the first Output's bytes.
        var decoder = new Utf8ChunkDecoder();
        if (tail.Length > 0 && decoder.Decode(tail, _chars) != 0)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, "Decoder tail decoded to text; it must be an incomplete UTF-8 prefix.");
        }

        _decoder = decoder;
        long next = snapshot.StreamSeq + tail.Length;
        LastSnapshotByteCount = byteCount;

        // Publish only over the offset observed now, and only if nothing has torn the session down
        // since: Dispose and a disconnect both set -1, and a blind write would resurrect a disposed
        // session (IsAttached true again) and raise SnapshotReceived into a pane that is gone. A
        // re-attach publishes over its previous positive offset, which is why this is not a CAS
        // from -1.
        long observed = Interlocked.Read(ref _expectedOffset);
        BeforeSnapshotPublishedForTest?.Invoke();
        if (Volatile.Read(ref _disposed) != 0 || _client is { IsConnected: false }) return;
        if (Interlocked.CompareExchange(ref _expectedOffset, next, observed) != observed) return;
        AfterSnapshotPublishedForTest?.Invoke();
        if (Volatile.Read(ref _disposed) != 0 || _client is { IsConnected: false })
        {
            // Disposed or disconnected after the publish but before the event: undo it rather than
            // notify a pane that has already been torn down (or whose client is gone).
            Interlocked.Exchange(ref _expectedOffset, -1);
            return;
        }

        // The snapshot is a new stream position: a t=f read parked for an output frame the daemon then did not send (a
        // resync) can never be claimed, and would count against the next chunk's.
        lock (_fileGate) _files.Clear();
        if (resync) Interlocked.Increment(ref _resyncCount);
        else Interlocked.Exchange(ref _attachedSeq, snapshot.StreamSeq); // AttachedSeq stays the attach's own
        SnapshotReceived?.Invoke(snapshot);
        Interlocked.Exchange(ref _deliveredOffset, next);
    }

    private readonly Lock _fileGate = new();
    private readonly List<(long Seq, string Path, byte[]? Data)> _files = new(); // the daemon's t=f reads for the output frame about to arrive (#887)

    /// <summary>
    /// Delivery thread: what the daemon read for a <c>t=f</c> command in the output frame that follows at <paramref name="seq"/> (the file's bytes, or null when it could not read it).
    /// Kept until that output frame has been parsed. A client that is not attached ignores it, as it ignores output.
    /// </summary>
    internal void DeliverFile(long seq, string path, byte[]? data)
    {
        long expected = Interlocked.Read(ref _expectedOffset);
        if (expected < 0) return;
        // The frame precedes the output frame at the next expected offset, and only that one: an entry for any other offset is not from a daemon this client can follow, and accepting
        // it would let a peer park file bytes for offsets that never arrive.
        if (seq != expected)
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, $"Session {Id}: file transfer at stream offset {seq}, expected {expected}.");
        lock (_fileGate)
        {
            // A daemon stages at most this much for one chunk (HeadlessTerminalSession); more is not a daemon this client can follow.
            long bytes = data?.Length ?? 0;
            foreach ((_, _, byte[]? entry) in _files) bytes += entry?.Length ?? 0;
            if (_files.Count >= MuxFrames.MaxFileTransfersPerChunk || bytes > MuxFrames.MaxFileTransferBytes)
                throw new MuxProtocolException(MuxErrorCodes.ProtocolError, $"Session {Id}: more file transfers at stream offset {seq} than a daemon forwards for one chunk.");
            _files.Add((seq, path, data));
        }
    }

    /// <summary>
    /// The reader to wire behind <see cref="Ntilde.VT.AnsiParser.ReadFileBytes"/> in a session whose image policy carries file transport (#887): called while the parser handles the
    /// output frame that carries a <c>t=f</c> command, it answers with what the daemon read for that very command (the first unclaimed entry for the path), or null
    /// (an unavailable payload, as the daemon answered) when there is none. A client never opens a file: the path names one on the daemon's host.
    /// </summary>
    public byte[]? ReadTransportFile(string? path)
    {
        if (path is null) return null;
        lock (_fileGate)
        {
            int index = _files.FindIndex(entry => string.Equals(entry.Path, path, StringComparison.Ordinal));
            if (index < 0) return null;
            byte[]? data = _files[index].Data;
            _files.RemoveAt(index);
            return data;
        }
    }

    private void DropFiles(long seq, bool unclaimedToo)
    {
        lock (_fileGate) _files.RemoveAll(entry => unclaimedToo ? entry.Seq == seq : entry.Seq != seq);
    }

    internal void DeliverOutput(long seq, ReadOnlySpan<byte> data)
    {
        long expected = Interlocked.Read(ref _expectedOffset);
        if (expected < 0) return; // not attached, or detached with frames still in flight
        if (seq != expected)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError,
                $"Session {Id}: output at stream offset {seq}, expected {expected}. Healing a gap here would silently desynchronise the pane.");
        }

        // Checked before the addition: a wrapped (negative) offset would read as "detached" and every
        // later frame would be dropped in silence, where the continuity rule demands a disconnect.
        if (expected > long.MaxValue - data.Length)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError,
                $"Session {Id}: {data.Length} bytes at stream offset {expected} would overflow the stream position.");
        }

        long next = expected + data.Length;
        if (Interlocked.CompareExchange(ref _expectedOffset, next, expected) != expected) return; // detached meanwhile

        int maxChars = Utf8ChunkDecoder.GetMaxCharCount(data.Length);
        if (_chars.Length < maxChars) _chars = new char[maxChars];
        int count = _decoder.Decode(data, _chars);
        DropFiles(seq, unclaimedToo: false); // entries for any other offset are stale
        try
        {
            OutputBytesReceived?.Invoke(data);
            if (count > 0) OnOutputReceived?.Invoke(new string(_chars, 0, count));
        }
        finally
        {
            DropFiles(seq, unclaimedToo: true); // what this chunk's commands did not claim is not for the next one
        }

        Interlocked.Exchange(ref _deliveredOffset, next);
    }

    internal void DeliverResize(long seq, int cols, int rows)
    {
        long expected = Interlocked.Read(ref _expectedOffset);
        if (expected < 0) return;
        if (seq != expected || cols <= 0 || rows <= 0)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError,
                $"Session {Id}: resize {cols}x{rows} at offset {seq}, expected offset {expected}.");
        }

        // MaxCells guards a snapshot's grid, but an in-stream resize can demand the same oversize
        // TerminalBuffer just as well - and unlike attach, there is no earlier point to refuse it at.
        long cells = (long)cols * rows;
        if (cells > _client.AttachLimits.MaxCells)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError,
                $"Session {Id}: resize grid {cols}x{rows} exceeds this client's {_client.AttachLimits.MaxCells}-cell ceiling.");
        }

        StreamResize?.Invoke(cols, rows);
    }

    internal void DeliverExited(int exitCode)
    {
        Volatile.Write(ref _exitCode, exitCode);
        Volatile.Write(ref _exited, 1);
        if (Interlocked.Exchange(ref _exitNotified, 1) == 0) OnExit?.Invoke(exitCode);
    }

    /// <remarks>
    /// These two are advisory, so each handler is isolated and its failure only logged: one that threw
    /// into the reader thread would end the connection for every session, and for a kill it would
    /// also swallow the <c>exited</c> that follows, the one event the pane cannot do without.
    /// </remarks>
    internal void DeliverSessionChanged(SessionChangedNotification changed)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (SupportsSessionEvents)
            Volatile.Write(ref _sharing, new SharingState(Math.Max(0, changed.AttachedClients), changed.InteractiveClients is int ic ? Math.Max(0, ic) : -1, changed.Title, changed.Cwd));
        RaiseSessionChanged();
    }

    internal void DeliverKeyboardCapabilities(int flags, bool? modifyOtherKeys = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Volatile.Write(ref _kittyKeyboardSupportedFlags, Math.Max(0, flags) & Ntilde.VT.KittyKeyboardState.SupportedFlags);
        if (modifyOtherKeys is bool supported) Volatile.Write(ref _modifyOtherKeysSupported, supported ? 1 : 0);
        RaiseSessionChanged();
    }

    private void RaiseSessionChanged()
    {
        if (SessionChanged is not { } handlers) return;
        foreach (Action handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(); }
            catch (Exception ex) { _client.SafeLog($"[MuxClient] a SessionChanged handler of session {Id} threw: {ex}"); }
        }
    }

    internal void DeliverKilled(string byClientKind)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _killedElsewhere, 1) != 0 || KilledElsewhere is not { } handlers) return;
        foreach (Action<string> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(byClientKind); }
            catch (Exception ex) { _client.SafeLog($"[MuxClient] a KilledElsewhere handler of session {Id} threw: {ex}"); }
        }
    }

    internal void DeliverFaulted(string message)
    {
        // Detach locally: the stream has explicitly ended, so any frame still in flight for this
        // session is ignored rather than read as a gap.
        Interlocked.Exchange(ref _expectedOffset, -1);
        if (Interlocked.Exchange(ref _faulted, 1) == 0) Faulted?.Invoke(message);
    }

    /// <remarks>
    /// Every handler runs even if an earlier one throws; the failures are rethrown together at the
    /// end so the client (which owns a logger) can report them without any handler being skipped.
    /// </remarks>
    internal void DeliverDisconnected(string? reason)
    {
        Interlocked.Exchange(ref _expectedOffset, -1);
        if (Disconnected is not { } handlers) return;

        List<Exception>? failures = null;
        foreach (Action<string?> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(reason); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }

        if (failures is not null) throw new AggregateException($"Disconnected handler(s) of session {Id} threw.", failures);
    }

    /// <summary>What sessionChanged reports, as one value. <see cref="AttachedClients"/> and <see cref="InteractiveClients"/> -1 = unknown.</summary>
    private sealed record SharingState(int AttachedClients, int InteractiveClients, string? Title, string? Cwd)
    {
        public static readonly SharingState Unknown = new(-1, -1, null, null);
    }

    private void RefreshSessionInfoIfStale()
    {
        if (Environment.TickCount64 - Interlocked.Read(ref _sessionInfoAtMs) < SessionInfoMaxAgeMs) return;
        if (!_client.IsConnected || Interlocked.Exchange(ref _sessionInfoInFlight, 1) != 0) return;

        // Task.Run, not a direct call: an async method runs synchronously on the CALLER's thread up
        // to its first true suspension point, and over a fast transport the whole request/response
        // round trip can race ahead and complete on other threads before this thread reaches that
        // point - which would make the "kicks off a refresh and returns immediately" cached read
        // above observe the NEW value instead, contradicting this property's contract.
        _ = Task.Run(RefreshInBackgroundAsync);
    }

    private async Task RefreshInBackgroundAsync()
    {
        try
        {
            await RefreshSessionInfoAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or MuxProtocolException or TimeoutException)
        {
            // The cached value stands; the next read retries.
        }
        finally
        {
            Volatile.Write(ref _sessionInfoInFlight, 0);
        }
    }
}
