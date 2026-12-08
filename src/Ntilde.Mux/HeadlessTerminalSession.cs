using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Ntilde.Mux.Contracts;
using Ntilde.Pty;
using Ntilde.Replay;
using Ntilde.VT;

namespace Ntilde.Mux;

/// <summary>
/// The authoritative side of one multiplexed terminal: a real session plus the headless parser and
/// buffer its raw bytes drive. Clients are downstream copies kept equal by snapshot + ordered events.
/// </summary>
/// <remarks>
/// <para>
/// <b>One parse thread.</b> Everything that touches <see cref="Buffer"/> or <see cref="Parser"/> runs
/// on <c>MuxParse-{id}</c>, which drains two queues with <c>TakeFromAny(control, data)</c>. Control
/// items (resize, presentation, attach, detach, invoke) outrank data and therefore always run
/// <em>between</em> <c>Process()</c> calls; data items (chunks, exit, flush barriers) keep arrival
/// order. Never the thread pool: see the #81 history in RustPtySession.
/// </para>
/// <para>
/// <b>Stream offset.</b> <see cref="StreamPosition"/> counts bytes fed to the decoder. An Output
/// frame carries the offset before its chunk; a ResizeEvent the offset it applies at; a snapshot
/// <c>StreamSeq + DecoderTail.Length == StreamPosition</c>; the decoder tail lives in the parser.
/// </para>
/// <para>
/// <b>The mux answers device queries</b>: <c>OnResponse</c> goes to the session and nowhere else.
/// </para>
/// </remarks>
public sealed class HeadlessTerminalSession : IDisposable, IMuxLagObserver
{
    internal const int DataQueueCapacity = 256;

    private readonly ITerminalSession _session;
    private readonly ITerminalByteOutput _byteOutput;
    private readonly TerminalBuffer _buffer;
    private readonly AnsiParser _parser;
    private readonly BlockingCollection<WorkItem> _control = new();
    private readonly BlockingCollection<WorkItem> _data = new(DataQueueCapacity);
    private readonly BlockingCollection<WorkItem>[] _queues;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _parseThread;
    private readonly Action<ReadOnlyMemory<byte>> _onRawOutput;
    private readonly Action<string> _onStringOutput = static _ => { };
    private readonly Action<int> _onExit;
    private readonly Action<string>? _log;
    private readonly List<IMuxFrameSink> _subscribers = new(); // parse thread only
    private readonly HashSet<IMuxFrameSink> _readOnlySinks = new(); // parse thread only: subscribers attached ReadOnly
    private readonly Dictionary<IMuxFrameSink, long> _attachRequestIds = new(); // parse thread only: each subscriber's latest successful attach

    // Parse thread only: what each subscriber's latest successful attach allowed its snapshot, for a resync's.
    private readonly Dictionary<IMuxFrameSink, (int MaxScrollbackRows, int MaxSnapshotBytes)> _snapshotLimits = new();

    /// <summary>
    /// Parse thread only: subscribers that had no room for an output frame (<see cref="MuxOfferResult.Lagging"/>), with
    /// the token of that offer and the stream offset the frame sat at. A lagging subscriber gets nothing that sits at a
    /// stream position (output, file transfers, resize events) until a snapshot has brought it back in step
    /// (<see cref="Resync"/>): when it has written what it had queued (<see cref="OnCaughtUp"/>), or at once when the
    /// child exits. It still gets everything else, and still counts as attached.
    /// </summary>
    private readonly Dictionary<IMuxFrameSink, (long Token, long FromOffset)> _laggingSinks = new();
    private long _lagToken;            // parse thread only: the last token handed out
    private long _resyncLoggedAtMs = long.MinValue / 2; // parse thread only: resyncs are reported at most once per ResyncLogIntervalMs
    private int _resyncsSinceLog;
    private long _resyncBytesSinceLog;
    private const long ResyncLogIntervalMs = 5000;

    // Parse thread only: what each interactive subscriber last presented as KittyKeyboardEnabled. The
    // parser's enable flag is the AND, and its supported flags the intersection, over these (Phase 4 spec §4 item 5); see RecomputeKitty.
    private readonly Dictionary<IMuxFrameSink, MuxPresentation> _kittyBySink = new();
    private readonly int _maxHistoryLimit;
    private int _historyRetentionRows;
    private readonly HashSet<IMuxFrameSink> _keyboardCapabilitySinks = new(); // opt-in includes read-only observers
    private bool _keyboardCapabilitiesPending;
    private readonly HashSet<IMuxFrameSink> _sixelLayoutSinks = new();
    private bool _sixelCellSizePending;
    private readonly List<(string Path, byte[]? Data)> _fileReads = new(); // the t=f files the chunk being parsed read, in command order (parse thread only; #887)
    private long _fileReadBytes; // what _fileReads holds
    private long _rawOffset;
    private long _lastOutputUnixMs; // 0 until the first chunk; written by the parse thread only, once per chunk
    private string _title;
    private string? _cwd;
    private int _cols;
    private int _rows;
    private int _attached;
    private int _interactive;
    private int _exited;
    private int _exitCode;
    private int _faulted;
    private int _disposed;
    private int _unsubscribed;
    private int _detachedByUser; // written on the parse thread only

    // Parse thread only: the interactive subscriber whose drop for refusing a frame left no interactive
    // subscriber, with its latest attach, until its own detach says what kind of departure that was
    // (spec §7.7). See DropRefusingSink and DecideForDroppedSink.
    // Accepted residual: a sink dropped this way stops counting as an interactive subscriber at once,
    // before its detach has run. When two interactive clients leave within one parse item (one is
    // dropped while the other's detach is still queued), the decision goes to whichever departure the
    // session processes last. That need not match the order in which the two detaches were queued.
    private (IMuxFrameSink Sink, long AttachRequestId)? _undecidedDrop;

    // sessionChanged coalescing (spec §4), parse thread only: at most one per interval, the trailing
    // one sent by the parse loop's own bounded wait (see ParseLoop).
    private readonly long _sessionChangedIntervalMs;
    private bool _sessionChangePending;
    private long _lastSessionChangeSentMs = long.MinValue / 2;
    private int _lastPublishedAttached;
    private int _lastPublishedInteractive;

    // Kill(by, kind): written before the child is disposed, read by ProcessExit on the parse thread.
    private IMuxFrameSink? _killedBy;
    private string _killedByKind = string.Empty;
    private int _killRequested;

    // Input writer (spec §4): SendInput runs on the connection reader thread; a child that stops
    // reading stdin would otherwise stall every session sharing that connection. One thread per
    // session keeps per-session order; the byte cap keeps a wedged child from growing the queue
    // without bound. Never the thread pool (a blocked write would pin a pool thread).
    private readonly record struct QueuedInput(string? Text, byte[]? Bytes, bool KeyboardText = false)
    {
        public long Charge => ((long)(Text?.Length ?? 0) * sizeof(char)) + (Bytes?.LongLength ?? 0);
    }
    private static readonly System.Text.UTF8Encoding StrictInputUtf8 = new(false, true);
    private readonly BlockingCollection<QueuedInput> _input = new();
    private readonly Thread _inputThread;
    private readonly long _maxQueuedInputBytes;
    private long _queuedInputBytes;
    private long _queuedKeyboardEchoBytes;
    private long _exitedAtMs;
    private int _inputDropLogged;

    // PostResize coalescing (any thread -> parse thread); see PostResize.
    private readonly object _pendingResizeGate = new();
    private (int Cols, int Rows)? _pendingResize;
    private MuxPresentation? _pendingPresentation;
    private int? _pendingHistory;
    private Dictionary<IMuxFrameSink, int>? _pendingHistoryBySink;
    private Dictionary<IMuxFrameSink, MuxPresentation>? _pendingKitty; // each sender's newest Kitty presentation in the pending burst
    private bool _resizeQueued;

    /// <summary>Tests only: raised with the session id once the input writer thread has started.</summary>
    internal static event Action<Guid, Thread>? InputThreadStartedForTest;

    internal int RequiredSixelRasterPolicy => _buffer.SixelRasterPolicyVersion;

    /// <summary>The session's <see cref="PersistentImagePolicy"/> (#838), fixed when it was spawned.</summary>
    internal int RequiredImagePolicy { get; }

    public HeadlessTerminalSession(Guid id, ITerminalSession session, HeadlessSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        _byteOutput = session as ITerminalByteOutput ?? throw new ArgumentException(
            $"{session.GetType().Name} does not implement {nameof(ITerminalByteOutput)}; the mux needs the raw bytes.",
            nameof(session));

        Id = id;
        _session = session;
        Command = options.Command;
        Arguments = options.Arguments;
        StartingDirectory = options.StartingDirectory;
        _initialRestoreState = options.RestoreState;
        if (_initialRestoreState != MuxSessionRestoreState.Live) _cwd = StartingDirectory;
        _detachedByUser = options.DetachedByUser ? 1 : 0;
        ForceConPtyFiltering = options.ForceConPtyFiltering;
        _title = options.Title;
        _log = options.Log;
        _cols = options.Cols;
        _rows = options.Rows;
        _maxQueuedInputBytes = options.MaxQueuedInputBytes;
        if (options.MaxHistory < 0 || options.MaxHistoryLimit < 0 || options.MaxScrollbackBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Retention rows must be nonnegative and the cell-byte ceiling positive.");
        _maxHistoryLimit = options.MaxHistoryLimit;
        _historyRetentionRows = Math.Min(options.MaxHistory, _maxHistoryLimit);
        _buffer = new TerminalBuffer(options.Cols, options.Rows, options.RequiredSixelRasterPolicy)
        {
            MaxScrollbackBytesLimit = options.MaxScrollbackBytes,
            MaxHistory = _historyRetentionRows,
        };
        _buffer.Modes.KittyKeyboard.SetSupportedFlags(options.KittyKeyboardSupportedFlags ?? KittyKeyboardState.FlagDisambiguateEscapeCodes);
        float cellWidth = InitialCellMetric(options.CellWidthPx, 10);
        float cellHeight = InitialCellMetric(options.CellHeightPx, 20);
        InitialCellWidth = cellWidth;
        InitialCellHeight = cellHeight;
        _parser = new AnsiParser(_buffer, options.ForceConPtyFiltering)
        {
            AllowModifyOtherKeysLevelThree = false,
            ImageDecoder = null,
            RetainSixelSources = true,
            AllowNonSixelImages = false,
            CellWidth = cellWidth,
            CellHeight = cellHeight,
            SixelCellSizeOverride = new SixelCellSize(cellWidth, cellHeight),
            AllowNativeKittyGraphics = false,
            KittyKeyboardEnabled = _buffer.Modes.KittyKeyboard.SupportedFlagMask != 0,
            DefaultBackground = options.DefaultBg is uint background ? TermColor.FromUint(background) : null,
        };
        // Kitty and iTerm2 images, placed from their headers with no decoder and retained for snapshots, as
        // every client of the session places them (#838); SIXEL only otherwise.
        RequiredImagePolicy = options.RequiredImagePolicy;
        PersistentImagePolicy.Apply(_parser, RequiredImagePolicy);
        // Kitty file transport (#887): only this daemon can read the file, so it reads under the direct pane's confinement and tells every client what it read, in order
        // (ForwardFileReads). Below the policy the reader stays null: a t=f probe answers ERR and a t=f transmit is refused, as before.
        if (PersistentImagePolicy.AllowsFileTransport(RequiredImagePolicy)) _parser.ReadFileBytes = ReadTransportFile;
        ApplyHostColors(options.DefaultFg, options.DefaultBg, options.CursorColor,
            options.SelectionFg, options.SelectionBg, options.AnsiPalette);
        (_session as ITerminalRecordingBoundary)?.SetRecordingSixelRasterPolicy(RequiredSixelRasterPolicy);
        (_session as ITerminalRecordingBoundary)?.UseHostRecordingBoundary();
        (_session as ITerminalRecordingCellMetrics)?.SetRecordingCellMetrics(cellWidth, cellHeight);
        // Keep replies ordered with keyboard input on the writer so parsing never blocks on stdin.
        _parser.OnResponse = text =>
        {
            if (_session is ITerminalByteInput { SupportsRawC1Replies: true } && _parser.Encode8BitReply(text) is { } bytes)
                EnqueueInput(new QueuedInput(null, bytes));
            else
                EnqueueInput(text);
        };
        _sessionChangedIntervalMs = (long)Math.Max(0, options.SessionChangedInterval.TotalMilliseconds);
        _parser.OnTitleChanged = title =>
        {
            _titleRequested = true; // even an empty one, and one the host already shows: a snapshot says a title was asked for
            if (title == _title) return; // a shell re-sending its title at every prompt is no change
            Volatile.Write(ref _title, title);
            MarkSessionChanged();
        };
        _parser.OnWorkingDirectoryChanged = cwd =>
        {
            if (cwd == _cwd) return;
            Volatile.Write(ref _cwd, cwd);
            MarkSessionChanged();
        };
        TrackShellIntegration();
        ProgramResume = options.ProgramResume;
        if (ProgramResume is { } resume) _parser.OnProgramResumeReport = resume.Receive;
        _queues = [_control, _data];
        _onRawOutput = OnRawOutput;
        _onExit = code => TryEnqueue(_data, WorkItem.ForExit(code));

        // The thread first: subscribing replays whatever arrived since spawn straight into the
        // bounded data queue, which would block this constructor if nobody were draining it.
        _parseThread = new Thread(ParseLoop) { IsBackground = true, Name = $"MuxParse-{id:N}" };
        _session.RecordingFailed += OnRecordingFailed;
        _parseThread.Start();
        _inputThread = new Thread(InputLoop) { IsBackground = true, Name = $"MuxInput-{id:N}" };
        _inputThread.Start();
        InputThreadStartedForTest?.Invoke(id, _inputThread);

        // Raw FIRST, then string. The string subscription is a no-op whose only job is to release
        // the session's own string replay buffer (nothing else ever subscribes to it here, so it
        // would grow for the session's lifetime) - and subscribing it first would make
        // RawOutputTap drop the retained startup bytes.
        try
        {
            _byteOutput.OnRawOutputReceived += _onRawOutput;
            _session.OnOutputReceived += _onStringOutput;
            _session.OnExit += _onExit;

            // The factory hands over an already-running session, and a short command can be gone
            // before the line above ran - RustPtySession does not replay OnExit to a late
            // subscriber. Reconcile once, after subscribing: queued behind the replayed output, so
            // clients still see the last bytes before Exited. If OnExit did fire too, the second
            // exit item is ignored.
            if (!_session.IsProcessRunning) TryEnqueue(_data, WorkItem.ForExit(_session.ExitCode));
        }
        catch
        {
            // The parse and input threads are already running: stop them (and drop whatever
            // subscriptions did succeed) so a constructor that throws leaves no thread behind. The
            // caller still owns the session and disposes it.
            Volatile.Write(ref _disposed, 1);
            _cts.Cancel();
            _input.CompleteAdding();
            try { Unsubscribe(); }
            catch (Exception ex) { Log($"[Mux] session {id}: unsubscribing after a failed construction threw: {ex.Message}"); }
            _parseThread.Join(TimeSpan.FromSeconds(5));
            _inputThread.Join(TimeSpan.FromSeconds(5));
            throw;
        }
    }

    public Guid Id { get; }
    public string Title => Volatile.Read(ref _title);

    /// <summary>The last OSC 7 directory the mux parser saw; null until the shell reports one.</summary>
    public string? Cwd => Volatile.Read(ref _cwd);

    public string Command { get; }
    public string? Arguments { get; }
    internal string? StartingDirectory { get; }
    internal float InitialCellWidth { get; }
    internal float InitialCellHeight { get; }
    internal Daemon.ProgramResumeTracker? ProgramResume { get; }
    private readonly MuxSessionRestoreState _initialRestoreState;
    internal MuxSessionRestoreState RestoreState =>
        _initialRestoreState == MuxSessionRestoreState.ProgramRestarted && ProgramResume?.RestoreConfirmed == true
            ? MuxSessionRestoreState.ProgramResumed
            : _initialRestoreState;
    public bool ForceConPtyFiltering { get; }
    public int Cols => Volatile.Read(ref _cols);
    public int Rows => Volatile.Read(ref _rows);
    public int AttachedClients => Volatile.Read(ref _attached);

    /// <summary><see cref="AttachedClients"/> without the read-only observers.</summary>
    public int InteractiveClients => Volatile.Read(ref _interactive);
    public bool IsExited => Volatile.Read(ref _exited) != 0;
    public int? ExitCode => IsExited ? Volatile.Read(ref _exitCode) : null;
    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;
    public long StreamPosition => Interlocked.Read(ref _rawOffset);

    /// <summary>
    /// Wall-clock time (Unix milliseconds) the parse thread last took a chunk of the child's output; null before the
    /// first. Stamped once per chunk, not per byte.
    /// </summary>
    public long? LastOutputUnixMs
    {
        get
        {
            long ms = Volatile.Read(ref _lastOutputUnixMs);
            return ms == 0 ? null : ms;
        }
    }

    /// <summary>
    /// The detach that left the session with no interactive subscribers was a user detach (spec §7.7);
    /// the next interactive attach clears it. Read-only observers neither set nor clear it.
    /// </summary>
    public bool DetachedByUser => Volatile.Read(ref _detachedByUser) != 0;

    /// <summary><see cref="Environment.TickCount64"/> when the mux saw the exit; 0 while running. Set before <see cref="IsExited"/>.</summary>
    public long ExitedAtMs => Interlocked.Read(ref _exitedAtMs);

    internal ITerminalSession Inner => _session;

    /// <summary>Tests only, and only while the parse thread is idle (after <see cref="FlushAsync"/>).</summary>
    internal TerminalBuffer Buffer => _buffer;

    /// <inheritdoc cref="Buffer"/>
    internal AnsiParser Parser => _parser;

    /// <summary>Tests: the parser's kitty keyboard flag, read on the parse thread after every control item queued before it.</summary>
    internal Task<bool> KittyKeyboardEnabled => InvokeAsync(() => _parser.KittyKeyboardEnabled);
    internal Task<bool> ModifyOtherKeysEnabled => InvokeAsync(() => _buffer.Modes.ModifyOtherKeys.IsSupported);
    internal Task<int> KittyKeyboardSupportedFlags => InvokeAsync(() => _buffer.Modes.KittyKeyboard.SupportedFlagMask);

    internal int QueuedDataCount => _data.Count;

    internal int QueuedControlCount => _control.Count;

    /// <summary>Bytes (UTF-16) queued for the input writer or being written by it.</summary>
    internal long QueuedInputBytes => Interlocked.Read(ref _queuedInputBytes);

    /// <summary>Tests only: overrides <see cref="HeadlessSessionOptions.MaxQueuedInputBytes"/> when positive.</summary>
    internal long MaxQueuedInputBytesForTest { get; set; }

    internal bool IsInputThreadAliveForTest => _inputThread.IsAlive;

    internal bool IsParseThreadAliveForTest => _parseThread.IsAlive;

    internal bool IsDisposedForTest => Volatile.Read(ref _disposed) != 0;

    private long MaxQueuedInputBytes => MaxQueuedInputBytesForTest > 0 ? MaxQueuedInputBytesForTest : _maxQueuedInputBytes;

    /// <summary>
    /// Thread-safe and non-blocking: queued for this session's input writer (input is independent
    /// of the output stream). Past <see cref="HeadlessSessionOptions.MaxQueuedInputBytes"/> of
    /// unwritten input, further input is dropped - the child has stopped reading stdin.
    /// </summary>
    public void SendInput(string text) => SendInput(text, keyboardText: false);

    internal void SendInput(string text, bool keyboardText)
    {
        if (IsExited || Volatile.Read(ref _disposed) != 0 || string.IsNullOrEmpty(text)) return;
        EnqueueInput(text, keyboardText);
    }

    /// <summary>Queues an owned byte copy. Acceptance is not acknowledgement from the child.</summary>
    internal bool TrySendInputBytes(ReadOnlySpan<byte> input, bool keyboardText = false)
    {
        if (IsExited || Volatile.Read(ref _disposed) != 0 || input.IsEmpty) return false;
        if (_session is not ITerminalByteInput { SupportsByteInput: true })
        {
            // Old/test child providers can still carry valid UTF-8 through their text API.
            // Invalid bytes must never become replacement characters or another input frame.
            try
            {
                // Charge retained UTF-16, not wire bytes: e.g. a 3-byte euro sign
                // still fits a 2-byte string budget. Count without materializing it.
                long decodedBytes = (long)StrictInputUtf8.GetCharCount(input) * sizeof(char);
                if (decodedBytes > MaxQueuedInputBytes - Interlocked.Read(ref _queuedInputBytes)) return false;
                return EnqueueInput(StrictInputUtf8.GetString(input), keyboardText);
            }
            catch (System.Text.DecoderFallbackException) { return false; }
        }
        if (input.Length > MaxQueuedInputBytes) return false;
        return EnqueueInput(new QueuedInput(null, input.ToArray(), keyboardText));
    }

    private bool EnqueueInput(string text, bool keyboardText = false) =>
        !string.IsNullOrEmpty(text) && EnqueueInput(new QueuedInput(text, null, keyboardText));

    private bool EnqueueInput(QueuedInput input)
    {
        long bytes = input.Charge;
        if (Interlocked.Add(ref _queuedInputBytes, bytes) > MaxQueuedInputBytes)
        {
            Interlocked.Add(ref _queuedInputBytes, -bytes);
            if (Interlocked.Exchange(ref _inputDropLogged, 1) == 0)
                Log($"[Mux] session {Id}: dropping input; the child is not reading stdin.");
            return false;
        }
        try
        {
            // Unbounded collection, byte-bounded admission: never block the connection reader.
            _input.Add(input, CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            Interlocked.Add(ref _queuedInputBytes, -bytes);
            return false;
        }
    }

    private void WriteQueuedInput(QueuedInput input)
    {
        // SRM may still be waiting in the data lane, so only the parser can decide whether to echo.
        if (input.KeyboardText) QueueKeyboardEcho(input);
        if (input.Text is { } text)
        {
            _session.SendInput(text);
            return;
        }
        if (_session is not ITerminalByteInput bytes || !bytes.TrySendInputBytes(input.Bytes))
            throw new InvalidOperationException("Child session declined byte input.");
    }

    /// <summary>
    /// The only caller of the child's SendInput. A throw is logged and the loop goes on: one failed
    /// write must not silently end input for the rest of the session's life.
    /// </summary>
    private void InputLoop()
    {
        try
        {
            foreach (QueuedInput input in _input.GetConsumingEnumerable(_cts.Token))
            {
                try
                {
                    WriteQueuedInput(input);
                    Volatile.Write(ref _inputDropLogged, 0);
                }
                catch (Exception ex)
                {
                    Log($"[Mux] session {Id}: SendInput failed: {ex.Message}");
                }
                finally
                {
                    // Charged until the write returns (PR #489 follow-up): a write blocked on a child
                    // that stopped reading is still input the child has not taken, and must count
                    // against the cap - un-charging it on take let one more cap's worth queue behind it.
                    Interlocked.Add(ref _queuedInputBytes, -input.Charge);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose, a failed constructor or the terminal exit cancelled the token: the normal end.
        }
    }

    /// <summary>
    /// Latest request wins. Presentation (if any) is applied first, so an in-band report uses the
    /// new cell size.
    /// </summary>
    /// <remarks>
    /// Coalesced: resize requests carry no reply, so nothing throttles a peer that sends them faster
    /// than the parse thread applies them. Only the newest size matters, so a burst collapses into a
    /// single queued item that applies whatever is pending when it runs - never an unbounded backlog
    /// of stale resizes starving output. The newest presentation any coalesced request carried is
    /// kept, since a later size-only request must not discard it.
    /// <para>
    /// No client is named here (in-process callers), so the presentation's kitty flag takes no part in
    /// the AND over interactive clients; see the overload that names the sender.
    /// </para>
    /// </remarks>
    public void PostResize(int cols, int rows, MuxPresentation? presentation) => PostResize(from: null, cols, rows, presentation);

    /// <summary>
    /// <paramref name="from"/> is the client that sent the resize. Its presentation's kitty flag is
    /// that client's own (Phase 4 spec §4 item 5), so a burst keeps each sender's newest one: latest
    /// wins only for the size and the session-wide fields.
    /// </summary>
    internal void PostResize(IMuxFrameSink? from, int cols, int rows, MuxPresentation? presentation, bool presentationOnly = false)
    {
        lock (_pendingResizeGate)
        {
            if (!presentationOnly) _pendingResize = (cols, rows);
            if (presentation is not null)
            {
                _pendingPresentation = presentation;
                if (presentation.MaxHistory is int history && history >= 0)
                {
                    if (from is null) _pendingHistory = Math.Max(_pendingHistory ?? 0, history);
                    else
                    {
                        _pendingHistoryBySink ??= new();
                        _pendingHistoryBySink[from] = Math.Max(_pendingHistoryBySink.GetValueOrDefault(from), history);
                    }
                }
                if (from is not null) (_pendingKitty ??= new())[from] = presentation;
            }

            if (_resizeQueued) return;
            _resizeQueued = true;
        }

        EnqueueControl(ApplyPendingResize);
    }

    private void ApplyPendingResize()
    {
        (int Cols, int Rows)? size;
        MuxPresentation? presentation;
        int? history;
        Dictionary<IMuxFrameSink, int>? historyBySink;
        Dictionary<IMuxFrameSink, MuxPresentation>? kitty;
        lock (_pendingResizeGate)
        {
            size = _pendingResize;
            presentation = _pendingPresentation;
            history = _pendingHistory;
            historyBySink = _pendingHistoryBySink;
            kitty = _pendingKitty;
            _pendingResize = null;
            _pendingPresentation = null;
            _pendingHistory = null;
            _pendingHistoryBySink = null;
            _pendingKitty = null;
            _resizeQueued = false;
        }

        ApplyHistoryRetention(history);
        if (historyBySink is not null)
            foreach (var (sink, requested) in historyBySink)
                if (_subscribers.Contains(sink) && !_readOnlySinks.Contains(sink)) ApplyHistoryRetention(requested);
        if (presentation is not null) ApplyPresentation(presentation);
        if (kitty is not null)
        {
            foreach ((IMuxFrameSink sink, MuxPresentation value) in kitty) RecordKitty(sink, value);
            RecomputeKitty();
        }

        if (size is { } s) ApplyResize(s.Cols, s.Rows);
    }

    internal void PostAttach(IMuxFrameSink sink, long requestId, int maxScrollbackRows, MuxPresentation presentation, int maxSnapshotBytes, MuxAttachMode mode = MuxAttachMode.Shared)
    {
        // Unlike PostResize/PostDetach, a dropped attach must still answer: the sink is a client
        // waiting on this specific requestId, and silence would leave it hung rather than told the
        // session is gone. OnDropped runs whether TryEnqueue refuses synchronously (below) or the
        // item is later found undelivered by DrainAfterStop.
        var item = WorkItem.ForAction(
            () => ExecuteAttach(sink, requestId, maxScrollbackRows, presentation, maxSnapshotBytes, mode),
            onDropped: () => ReplySessionExited(sink, requestId));
        if (!TryEnqueue(_control, item)) item.OnDropped!();
    }

    /// <summary>
    /// Phase 5 <c>readScreen</c>: the screen is captured on the parse thread, which also answers
    /// <paramref name="requestId"/> on <paramref name="sink"/>, as an attach does, but nothing is subscribed. Like an
    /// attach it is always answered: an item dropped because the session stopped gets <c>session_exited</c>.
    /// <paramref name="hasActiveChildProcesses"/> is probed by the caller, off this thread.
    /// </summary>
    internal void PostReadScreen(IMuxFrameSink sink, long requestId, int maxScrollbackRows, int maxSnapshotBytes, bool hasActiveChildProcesses)
    {
        var item = WorkItem.ForAction(
            () => ExecuteReadScreen(sink, requestId, maxScrollbackRows, maxSnapshotBytes, hasActiveChildProcesses),
            onDropped: () => Reply(sink, requestId, MuxErrorCodes.SessionExited, $"Session {Id} has exited; its screen cannot be read."));
        if (!TryEnqueue(_control, item)) item.OnDropped!();
    }

    /// <summary>
    /// <paramref name="attachRequestId"/> names the attach this detach undoes; if the sink has since
    /// subscribed through a newer attach, the detach is stale and ignored. Decided here, not on the
    /// connection: only the parse thread knows which attaches took effect, and a newer attach that was
    /// refused or failed must not supersede anything.
    /// </summary>
    internal void PostDetach(IMuxFrameSink sink, bool userDetached = false, long? attachRequestId = null) =>
        EnqueueControl(() =>
        {
            if (attachRequestId is long undone && _attachRequestIds.TryGetValue(sink, out long latest) && latest > undone) return;
            if (!_subscribers.Remove(sink))
            {
                DecideForDroppedSink(sink, userDetached, attachRequestId);
                return;
            }

            bool wasReadOnly = _readOnlySinks.Contains(sink);
            Forget(sink);

            // Only the detach that leaves no interactive subscriber decides; a connection closing is
            // never a user detach, and a read-only observer leaving decides nothing (spec §7.7).
            if (!wasReadOnly && !HasOtherInteractiveSubscriber(sink)) Volatile.Write(ref _detachedByUser, userDetached ? 1 : 0);
            PublishAttachedCount();
        });

    internal Task<T> InvokeAsync<T>(Func<T> func) => InvokeAsync(_control, func);

    private Task<T> InvokeAsync<T>(BlockingCollection<WorkItem> queue, Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action onDropped = () => tcs.TrySetException(new ObjectDisposedException(nameof(HeadlessTerminalSession)));
        var item = WorkItem.ForAction(
            () =>
            {
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            },
            onDropped: onDropped);
        if (!TryEnqueue(queue, item)) onDropped();
        return tcs.Task;
    }

    /// <summary>Completes once every data item queued before it (chunks, exit) has been processed.</summary>
    internal Task FlushAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = WorkItem.ForAction(() => tcs.TrySetResult(), onDropped: () => tcs.TrySetResult());
        if (!TryEnqueue(_data, item)) tcs.TrySetResult();
        return tcs.Task;
    }

    /// <summary>
    /// Ends the session. Clients learn it through Exited, in stream order after every byte already
    /// queued; then the parse thread stops and unsubscribes. No client is named (the shutdown path),
    /// so no <c>killed</c> is sent.
    /// </summary>
    public void Kill() => Kill(by: null, byClientKind: null);

    /// <summary>
    /// A client killed it: the other v2 subscribers get <c>killed</c> before <c>exited</c> (spec §5).
    /// The killer is recorded BEFORE the child is disposed, because the child's own OnExit may be the
    /// exit item that reaches the parse thread first.
    /// </summary>
    internal void Kill(IMuxFrameSink? by, string? byClientKind)
    {
        if (byClientKind is not null)
        {
            Volatile.Write(ref _killedBy, by);
            Volatile.Write(ref _killedByKind, byClientKind);
            Volatile.Write(ref _killRequested, 1);
        }

        try { _session.Dispose(); }
        catch (Exception ex) { Log($"[Mux] session {Id}: disposing the child failed: {ex.Message}"); }
        TryEnqueue(_data, WorkItem.ForExit(null, terminal: true));
    }

    internal TerminalStateSnapshot CaptureSnapshot(int maxScrollbackRows, bool includeImages = true)
    {
        if (Thread.CurrentThread != _parseThread)
        {
            throw new InvalidOperationException("CaptureSnapshot must run on the session's parse thread; post it with InvokeAsync.");
        }

        TerminalStateSnapshot snapshot = _buffer.ExportState(maxScrollbackRows, includeImages);
        snapshot.Parser = _parser.ExportState();
        snapshot.DecoderTail = _parser.PendingOutputBytes.ToArray();
        snapshot.StreamSeq = Interlocked.Read(ref _rawOffset) - snapshot.DecoderTail.Length;

        // What only a parser of the whole stream knows, for a client that is handed this state in place of the bytes
        // (an attach, and a resync above all): the directory the shell last reported, and where the shell is in its
        // command cycle. Taken with the rest, between two chunks, so all of it describes one stream position.
        snapshot.WorkingDirectory = Cwd;
        snapshot.TitleRequested = _titleRequested;
        // The stream's id goes out before its first mark, so that a client attached to a shell that has not yet sent one
        // can still tell it from the fresh shell a daemon restart starts under the same session id.
        TerminalShellIntegrationState shell = snapshot.Shell ??= new TerminalShellIntegrationState();
        shell.Stream = _shellStreamId;
        if (_shellSeq > 0)
        {
            shell.Sequence = _shellSeq;
            shell.Marks = _shellMarks.ConvertAll(static mark => new TerminalShellLifecycleMark
            {
                Sequence = mark.Sequence,
                Kind = mark.Kind,
                ExitCode = mark.ExitCode,
                DurationMs = mark.DurationMs,
            });
            shell.LostThrough = _shellMarksLostThrough;
            shell.ExitCode = _shellExitCode;
        }

        return snapshot;
    }

    // The OSC 133 lifecycle marks the stream carried, parse thread only (the parser's mark callbacks): see TrackShellIntegration.
    private const int MaxShellMarks = 32;
    private bool _titleRequested; // parse thread: the stream has asked for a window title (OSC 0/2) at least once
    private readonly Guid _shellStreamId = Guid.NewGuid(); // this shell's stream: a session id can outlive it
    private long _shellSeq;
    private readonly List<TerminalShellLifecycleMark> _shellMarks = new();
    private long _shellMarksLostThrough; // the newest C or D that no longer fits _shellMarks
    private int? _shellExitCode;         // the last code a D carried since the latest C
    private long? _shellAcceptedAtMs;    // TickCount64 at the C of the open command, for a D that reports no duration

    /// <summary>
    /// Follows the OSC 133 marks of the stream, for snapshots (<see cref="TerminalStateSnapshot.Shell"/>): a short list
    /// of the newest marks, in order. A client that parses the stream hears each mark itself; one that is given a
    /// snapshot in place of a stretch of it (a resync, or an attach to a shell already at its prompt) raises the ones
    /// it has not heard from this list, so that it ends where a client that parsed everything would. It does not infer
    /// them from counts.
    /// <para>
    /// The buffer's tracked marks are kept as a window's pane keeps them from the same callbacks, so that the snapshot
    /// carries what that pane's buffer would hold had it parsed the same bytes: the output region is taken at
    /// <c>C</c>, and both marks go at <c>D</c> (the parser itself sets the command-start mark at <c>B</c> and never
    /// clears it). Nothing else in this process reads them.
    /// </para>
    /// </summary>
    private void TrackShellIntegration()
    {
        _parser.OnPromptReady = () => AddShellMark(TerminalShellIntegrationState.PhasePrompt);
        _parser.OnCommandStarted = _ => AddShellMark(TerminalShellIntegrationState.PhaseInput);
        _parser.OnCommandAccepted = _ =>
        {
            AddShellMark(TerminalShellIntegrationState.PhaseRunning);
            _shellExitCode = null;
            _shellAcceptedAtMs = Environment.TickCount64;
            _buffer.CommandOutputStartMark =
                CommandOutputReader.TryCaptureOutputStart(_buffer, _buffer.CommandStartMark, out ShellIntegrationMark outputStart) ? outputStart : null;
        };
        _parser.OnCommandFinishedDetailed = (exitCode, durationMs) =>
        {
            // A D without a code (a shell may send a bare one) leaves the code a pane shows as it is, so it must not
            // blank it here either.
            _shellExitCode = exitCode ?? _shellExitCode;

            // The first D after a C ends that command. A client that is handed this mark in place of the D has no clock
            // for it (its own would run on to whenever it was resynchronised), so the duration is measured here when the
            // D does not report one. A further D with no C before it (a shell may send one at every prompt) has none.
            long? duration = durationMs;
            if (_shellAcceptedAtMs is long acceptedAt)
            {
                duration ??= Math.Max(0, Environment.TickCount64 - acceptedAt);
                _shellAcceptedAtMs = null;
            }

            AddShellMark(TerminalShellIntegrationState.PhaseFinished, exitCode, duration);
            _buffer.ClearTrackedShellMarks();
        };
    }

    private void AddShellMark(int kind, int? exitCode = null, long? durationMs = null)
    {
        // A prompt mark that a newer one of the same prompt replaces tells a client nothing more: an A starts the
        // prompt over, and a B is printed again at every repaint. Without this a prompt that repaints (a clock, a
        // reset-prompt) would push the commands out of the list.
        if (kind == TerminalShellIntegrationState.PhasePrompt)
        {
            while (_shellMarks.Count > 0 && _shellMarks[^1].Kind is TerminalShellIntegrationState.PhasePrompt or TerminalShellIntegrationState.PhaseInput)
            {
                _shellMarks.RemoveAt(_shellMarks.Count - 1);
            }
        }
        else if (kind == TerminalShellIntegrationState.PhaseInput && _shellMarks.Count > 0 && _shellMarks[^1].Kind == TerminalShellIntegrationState.PhaseInput)
        {
            _shellMarks.RemoveAt(_shellMarks.Count - 1);
        }

        _shellMarks.Add(new TerminalShellLifecycleMark { Sequence = ++_shellSeq, Kind = kind, ExitCode = exitCode, DurationMs = durationMs });
        while (_shellMarks.Count > MaxShellMarks)
        {
            TerminalShellLifecycleMark dropped = _shellMarks[0];
            _shellMarks.RemoveAt(0);
            if (dropped.Kind is TerminalShellIntegrationState.PhaseRunning or TerminalShellIntegrationState.PhaseFinished) _shellMarksLostThrough = dropped.Sequence;
        }
    }

    private readonly object _flightOwnersGate = new();
    private readonly HashSet<Guid> _flightOwners = new();

    // Admit synchronously to preserve order relative to later output and requests.
    private Task<T> AtRecordingBoundaryAsync<T>(Func<T> operation, bool allowStopped = true)
    {
        if (Thread.CurrentThread == _parseThread) return Task.FromResult(operation());
        return CompleteRecordingBoundaryAsync(InvokeAsync(_data, operation), operation, allowStopped);
    }

    private async Task<T> CompleteRecordingBoundaryAsync<T>(Task<T> pending, Func<T> operation, bool allowStopped)
    {
        try { return await pending.ConfigureAwait(false); }
        catch (ObjectDisposedException ex) when (allowStopped && ex.ObjectName == nameof(HeadlessTerminalSession))
        {
            return await Task.Run(() =>
            {
                ObjectDisposedException.ThrowIf(!_parseThread.Join(TimeSpan.FromSeconds(5)), this);
                return operation();
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private readonly ConcurrentDictionary<IMuxFrameSink, byte> _recordingObservers = new();
    internal int RecordingObserverCountForTest => _recordingObservers.Count;

    internal Task RemoveRecordingObserverAsync(IMuxFrameSink sink) => AtRecordingBoundaryAsync(() => _recordingObservers.TryRemove(sink, out _));

    private void BroadcastRecordingFailure(MuxOutboundFrame frame)
    {
        // Starting a recorder does not require attaching a terminal output stream.
        var targets = new HashSet<IMuxFrameSink>(_subscribers);
        targets.UnionWith(_recordingObservers.Keys);
        try
        {
            foreach (IMuxFrameSink sink in targets)
            {
                if (sink.TryEnqueue(frame)) continue;
                _subscribers.Remove(sink);
                _recordingObservers.TryRemove(sink, out _);
                DropRefusingSink(sink);
            }
        }
        finally { frame.Release(); }
    }

    private void OnRecordingFailed(RecordingFailure failure)
    {
        EnqueueControl(() =>
        {
            BroadcastRecordingFailure(MuxFrames.Notification(new MuxNotification
            {
                Method = MuxMethods.RecordingFailed,
                Params = MuxFrames.ToElement(new RecordingFailedNotification
                {
                    SessionId = Id,
                    RecordingId = failure.RecordingId,
                    Kind = failure.Kind.ToString(),
                    Message = failure.Message
                }, MuxJsonContext.Default.RecordingFailedNotification)
            }));
        });
    }

    // Admit synchronously to preserve order; await disk readiness outside the parser queue.
    internal Task<StartRecordingResult> StartRecordingAsync(string path, IMuxFrameSink? observer = null) => AtRecordingBoundaryAsync(() =>
    {
        SetRecordingMetrics();
        if (observer is not null) _recordingObservers.TryAdd(observer, 0);
        Task ready = _session.StartRecordingAsync(path);
        return ConfirmRecordingAsync(ready, _session.RecordingId);
    }, allowStopped: false).Unwrap();

    private static async Task<StartRecordingResult> ConfirmRecordingAsync(Task ready, Guid id)
    {
        await ready.ConfigureAwait(false);
        return new StartRecordingResult { RecordingId = id };
    }

    internal Task EnableFlightRecordingAsync(Guid owner, long maxBytes) => AtRecordingBoundaryAsync(() =>
    {
        lock (_flightOwnersGate)
        {
            if (!_flightOwners.Contains(owner))
            {
                SetRecordingMetrics();
                _session.EnableFlightRecording(maxBytes);
                _flightOwners.Add(owner);
            }
        }
        return 0;
    }, allowStopped: false);

    internal Task DisableFlightRecordingAsync(Guid owner) => AtRecordingBoundaryAsync(() =>
    {
        lock (_flightOwnersGate)
        {
            if (_flightOwners.Remove(owner) && _flightOwners.Count == 0) _session.DisableFlightRecording();
        }
        return 0;
    });

    private void SetRecordingMetrics() => (_session as ITerminalRecordingCellMetrics)?.SetRecordingCellMetrics(
        _parser.SixelCellWidthPx ?? 10, _parser.SixelCellHeightPx ?? 20);

    internal Task StopRecordingAsync() => AtRecordingBoundaryAsync(() => _session.StopRecordingAsync()).Unwrap();

    internal ExportFlightResult ExportFlight() => ExportFlightAsync().GetAwaiter().GetResult();

    internal async Task<ExportFlightResult> ExportFlightAsync()
    {
        var write = await AtRecordingBoundaryAsync(() => _session.CaptureFlightRecording()).ConfigureAwait(false);
        if (write is null) return new ExportFlightResult { Exported = false };
        return await Task.Run(() => WriteFlightExport(write), CancellationToken.None).ConfigureAwait(false);
    }

    private static ExportFlightResult WriteFlightExport(Func<string, FlightExportInfo> write)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ntilde-mux-flight-{Guid.NewGuid():N}.rec");
        try
        {
            FlightExportInfo info = write(path);

            return new ExportFlightResult
            {
                Exported = true,
                Bytes = File.ReadAllBytes(path),
                EventCount = info.EventCount,
                FirstEventMs = info.FirstEventMs,
                LastEventMs = info.LastEventMs,
                TruncatedAtStart = info.TruncatedAtStart,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new ExportFlightResult { Exported = false };
        }
        finally
        {
            // Best-effort cleanup of our own temp file: the export already succeeded or failed on
            // its own terms, and a leftover file in %TEMP% is not worth failing the reply over.
            try { File.Delete(path); }
            catch (IOException) { /* in use or already gone - leave it to the OS temp sweep */ }
            catch (UnauthorizedAccessException) { /* same: cleanup is best-effort */ }
        }
    }

    /// <summary>
    /// Stops producers before bounded thread joins; native source ownership is cleared only after parsing has stopped.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Cancel FIRST: a producer parked in _data.Add holds RawOutputTap's lock while it waits, and
        // the unsubscribe below needs that lock. Cancelling throws it out of Add. It also ends the
        // input writer's wait; CompleteAdding makes a late SendInput fail fast instead of queueing.
        _cts.Cancel();
        _input.CompleteAdding();
        Unsubscribe();
        bool parseThreadStopped = Thread.CurrentThread == _parseThread
            || _parseThread.Join(TimeSpan.FromSeconds(5));

        // Ordinarily redundant with ParseLoop's own finally (Join waited for it to run), but cheap
        // and idempotent, and it still protects the join-timeout edge case: nothing posted around
        // this point should be able to sit in a queue forever.
        _control.CompleteAdding();
        _data.CompleteAdding();
        DrainAfterStop();
        if (parseThreadStopped && _buffer.SixelRasterPolicyVersion != 0) _buffer.ClearImages();
        try { _session.Dispose(); }
        catch (Exception ex) { Log($"[Mux] session {Id}: disposing the child failed: {ex.Message}"); }

        // Joined AFTER the child is disposed: a writer blocked in a write to a child that stopped
        // reading stdin is released by the child going away, not by the token. An idle writer has
        // already left on the cancellation above. A write that races the child's disposal fails
        // and is logged by InputLoop, as it would have been on the reader thread before.
        bool inputThreadStopped = Thread.CurrentThread == _inputThread
            || _inputThread.Join(TimeSpan.FromSeconds(2));

        // Only once the parse thread is gone: it is the one thread that still reads the token and
        // takes from the queues. A late producer (the tap handler, OnExit) that slipped past the
        // _disposed check meets ObjectDisposedException in TryEnqueue, which treats it as closed.
        // If the join timed out, the thread is wedged and these are left to the finalizer rather
        // than yanked out from under it.
        if (parseThreadStopped && Thread.CurrentThread != _parseThread)
        {
            _control.Dispose();
            _data.Dispose();
        }

        // Same rule for the input writer's collection; the token is read by both threads.
        bool inputThreadGone = inputThreadStopped && Thread.CurrentThread != _inputThread;
        if (inputThreadGone) _input.Dispose();
        if (inputThreadGone && parseThreadStopped && Thread.CurrentThread != _parseThread) _cts.Dispose();
    }

    private void OnRawOutput(ReadOnlyMemory<byte> chunk)
    {
        if (chunk.IsEmpty) return;

        // The tap hands over an array the producer never touches again (ITerminalByteOutput), so it
        // is queued as-is: the one copy this path makes is the tap's own.
        byte[] data = MemoryMarshal.TryGetArray(chunk, out ArraySegment<byte> segment)
            && segment.Offset == 0 && segment.Count == segment.Array!.Length
            ? segment.Array
            : chunk.ToArray();
        TryEnqueue(_data, WorkItem.ForData(data));
    }

    private void EnqueueControl(Action action) => TryEnqueue(_control, WorkItem.ForAction(action));

    private bool TryEnqueue(BlockingCollection<WorkItem> queue, WorkItem item)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            queue.Add(item, _cts.Token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>
    /// Consumes ordered controls/output and closes pending work on stop; disposal then clears native BCL source owners.
    /// </summary>
    private void ParseLoop()
    {
        try
        {
            while (true)
            {
                WorkItem item;
                if (_sessionChangePending)
                {
                    // The delayed flush: while a change is pending, wait at most until it is due. An
                    // idle session wakes at the deadline - no timer, no thread pool (spec §4).
                    int wait = SessionChangeWaitMs();
                    if (wait == 0)
                    {
                        FlushSessionChanged();
                        continue;
                    }

                    // A timed-out wait only re-checks the deadline: an OS wait can return up to a tick
                    // before TickCount64 agrees the time is up, and flushing then would undercut the interval.
                    if (BlockingCollection<WorkItem>.TryTakeFromAny(_queues, out item, wait, _cts.Token) < 0) continue;
                }
                else
                {
                    BlockingCollection<WorkItem>.TakeFromAny(_queues, out item, _cts.Token);
                }

                Execute(item);
                if (item.Kind == WorkKind.Exit && item.Terminal) break;
                FlushKeyboardCapabilities();
                FlushSixelCellSize();
                if (_sessionChangePending && SessionChangeWaitMs() == 0) FlushSessionChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose (or the terminal exit) cancelled the token: the normal way this loop ends.
        }
        catch (Exception ex)
        {
            Log($"[Mux] session {Id}: parse loop terminated: {ex}");
            EnterFaulted($"The session's parse loop terminated: {ex.GetType().Name}.");
        }
        finally
        {
            // Covers every stop path: a natural terminal-exit break (Kill) and the
            // OperationCanceledException a Dispose()-triggered cancellation throws both land here.
            // CompleteAdding waits for any in-flight Add and releases anything blocked on a full
            // queue (which TryEnqueue's catch turns into a dropped item), so nothing posted after
            // this point can be silently queued forever - it either fails TryEnqueue synchronously
            // or is picked up, un-executed, by the drain right after.
            _control.CompleteAdding();
            _data.CompleteAdding();
            DrainAfterStop();
            if (Volatile.Read(ref _disposed) != 0 && _buffer.SixelRasterPolicyVersion != 0) _buffer.ClearImages();
        }
    }

    private void Execute(WorkItem item)
    {
        switch (item.Kind)
        {
            case WorkKind.Data:
                ProcessChunk(item.Data!);
                break;
            case WorkKind.Action:
                try { item.Action!(); }
                catch (Exception ex) { Log($"[Mux] session {Id}: control action failed: {ex}"); }
                break;
            case WorkKind.Exit:
                ProcessExit(item.ExitCode, item.Terminal);
                break;
        }
    }

    // Put echo ahead of the child's response in the ordered data lane. Echo cannot stall stdin.
    private void QueueKeyboardEcho(QueuedInput input)
    {
        long charge = input.Charge;
        void Release() => Interlocked.Add(ref _queuedKeyboardEchoBytes, -charge);
        if (Interlocked.Add(ref _queuedKeyboardEchoBytes, charge) <= MaxQueuedInputBytes)
        {
            var item = WorkItem.ForAction(() =>
            {
                try { EchoKeyboardText(input); }
                finally { Release(); }
            }, Release);

            try
            {
                if (_data.TryAdd(item)) return;
            }
            catch (InvalidOperationException) { /* Teardown closed the data queue. */ }
        }
        Release();
    }

    private void EchoKeyboardText(QueuedInput input)
    {
        if (!_parser.PendingOutputBytes.IsEmpty || !_buffer.Modes.IsLocalEchoEnabled) return;

        string text;
        try { text = input.Text ?? StrictInputUtf8.GetString(input.Bytes!); }
        catch (System.Text.DecoderFallbackException) { return; }

        if (!_parser.CanEchoKeyboardText(text)) return;

        // The same stream feeds the daemon and attached panes. Temporarily select UTF-8
        // for committed keyboard text, then restore the child's single-byte coding.
        byte[] echo = _parser.UsesLatin1OutputCoding
            ? StrictInputUtf8.GetBytes("\u001b%G" + text + "\u001b%@")
            : input.Bytes ?? StrictInputUtf8.GetBytes(text);
        ProcessChunk(echo, childOutput: false);
    }

    private void ProcessChunk(byte[] data, bool childOutput = true)
    {
        long seq = Interlocked.Read(ref _rawOffset);
        Interlocked.Exchange(ref _rawOffset, seq + data.Length);
        if (childOutput) Volatile.Write(ref _lastOutputUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        // A faulted parser no longer tracks the child; feeding clients a stream the mux cannot
        // vouch for would only make them diverge from something that is itself wrong.
        if (IsFaulted) return;

        _fileReads.Clear();
        _fileReadBytes = 0;
        if (childOutput) (_session as ITerminalRecordingBoundary)?.RecordOutputAtHostBoundary(data);
        try
        {
            _parser.ProcessBytes(data);
        }
        catch (Exception ex)
        {
            Log($"[Mux] session {Id} faulted: the parser threw at stream offset {seq}: {ex}");
            EnterFaulted($"The parser threw at stream offset {seq}: {ex.GetType().Name}.");
            return;
        }

        // Only when somebody follows the stream (the lagging are subscribers too): a frame nobody is offered would
        // still cost a buffer and a copy of the chunk, on the path a flood runs through.
        if (_subscribers.Count > _laggingSinks.Count)
        {
            ForwardFileReads(seq);
            BroadcastOutput(MuxFrames.Output(Id, seq, data), seq);
        }

        _fileReads.Clear();
        _fileReadBytes = 0;
    }

    /// <summary>
    /// The parser's reader for <c>t=f</c> (#887), on the parse thread: reads the file as a direct pane would, remembers the result for <see cref="ForwardFileReads"/>, and answers the
    /// parser with it. What one chunk may stage is bounded (<see cref="MuxFrames.MaxFileTransfersPerChunk"/> reads, <see cref="MuxFrames.MaxFileTransferBytes"/> bytes in all, each file
    /// within what is left), so a small output chunk naming one big file again and again cannot hold gigabytes: a read past a bound is unavailable for everyone. A path no frame can
    /// carry, and a read past the count, are unavailable without an entry: a client that is asked for such a path finds none, which is the same answer.
    /// </summary>
    internal byte[]? ReadTransportFile(string path)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(path) > MuxFrames.MaxFileTransferPathBytes || _fileReads.Count >= MuxFrames.MaxFileTransfersPerChunk) return null;
        long room = MuxFrames.MaxFileTransferBytes - _fileReadBytes;
        byte[]? data = room > 0 ? KittyTransportFile.Read(path, room) : null;
        _fileReadBytes += data?.Length ?? 0;
        _fileReads.Add((path, data));
        return data;
    }

    /// <summary>Tells every subscriber what the chunk's <c>t=f</c> commands read, before the chunk's output frame (the client uses each result at exactly that point of the stream).</summary>
    private void ForwardFileReads(long seq)
    {
        foreach ((string path, byte[]? data) in _fileReads)
        {
            // Offered as the output frame it precedes is: a subscriber with no room for a file starts lagging here, and
            // is then not offered the chunk either. Nobody left following: no frame is built.
            if (_subscribers.Count <= _laggingSinks.Count) return;
            BroadcastOutput(MuxFrames.FileTransfer(Id, seq, path, data ?? ReadOnlySpan<byte>.Empty, data is not null), seq);
        }
    }

    private void ProcessExit(int? code, bool terminal)
    {
        if (!IsExited)
        {
            Volatile.Write(ref _exitCode, code ?? _session.ExitCode ?? -1);
            Interlocked.Exchange(ref _exitedAtMs, Environment.TickCount64); // before _exited: a reaper that sees the exit sees its time
            Volatile.Write(ref _exited, 1);
            // The child's end is the TTY hangup that UAPI.15 (OSC 3008) says must drop every context; this parser is the authoritative one for a persistent session.
            _parser.ResetContexts();
            if (_subscribers.Count > 0)
            {
                // No output follows the exit, so nothing else would bring a lagging subscriber back in step: it gets the
                // final screen now, queued behind what it still has to read, and then the exit like everyone else.
                ResyncAllLagging();
                if (Volatile.Read(ref _killRequested) != 0) SendKilled();

                // One whose snapshot found no room is lagging still: its exit follows its snapshot (Resync), or the
                // session's end below.
                Broadcast(ExitedFrame(), FollowingOnly());
            }
        }

        if (terminal)
        {
            // The session ends here, so a subscriber still lagging (its resync found no room, now or when the child
            // exited before it was killed) has no later turn: it is given its final screen, room or not, and then the
            // exit it was not sent above.
            foreach (IMuxFrameSink sink in _laggingSinks.Keys.ToArray()) Resync(sink, announceExit: true, last: true);
            ForgetAll();
            PublishAttachedCount();

            // Cancel FIRST, same as Dispose and for the same reason: a producer parked in
            // _data.Add (reached from inside RawOutputTap.Publish, which invokes handlers while
            // holding its own lock) blocks holding that lock until its Add is released or
            // cancelled. Unsubscribe needs that same lock to remove the handler, so unsubscribing
            // before cancelling can deadlock this thread against its own producer.
            _cts.Cancel();
            Unsubscribe();
        }
    }

    /// <summary>
    /// Every exit path reports the subscription that actually resulted (<see cref="IMuxFrameSink.OnSubscriptionState"/>).
    /// On success that repeats the report made just before the snapshot was enqueued; the report is
    /// idempotent state, not an event, so the repeat is harmless and keeps one rule for every path.
    /// </summary>
    private void ExecuteAttach(IMuxFrameSink sink, long requestId, int maxScrollbackRows, MuxPresentation presentation, int maxSnapshotBytes, MuxAttachMode mode)
    {
        try
        {
            ExecuteAttachCore(sink, requestId, maxScrollbackRows, presentation, maxSnapshotBytes, mode);
        }
        finally
        {
            ReportSubscription(sink, _subscribers.Contains(sink), _readOnlySinks.Contains(sink));
        }
    }

    private void ExecuteAttachCore(IMuxFrameSink sink, long requestId, int maxScrollbackRows, MuxPresentation presentation, int maxSnapshotBytes, MuxAttachMode mode)
    {
        // A re-attach keeps the sink's existing subscription until its new snapshot is actually
        // enqueued: if this attempt fails (snapshot_too_large once the scrollback has grown), the
        // client keeps its old position and must go on receiving the stream it already has - not
        // silently starve while still believing it is attached. Until then it is an ordinary
        // subscriber, so it also gets this attach's ResizeEvent, then the snapshot that supersedes it.
        if (IsFaulted)
        {
            Reply(sink, requestId, MuxErrorCodes.Internal, $"Session {Id} is faulted; its state no longer tracks the child.");
            return;
        }

        // Exclusivity is decided here, inside the one attach item on the one parse thread: every
        // attach to this session from any connection runs serially on this thread, so nothing can
        // subscribe between this check and the subscription below (Phase 3 spec §3).
        if (mode == MuxAttachMode.IfUnattached && HasOtherInteractiveSubscriber(sink))
        {
            Reply(sink, requestId, MuxErrorCodes.SessionAttached, $"Session {Id} is attached to another client.");
            return;
        }

        bool readOnly = mode == MuxAttachMode.ReadOnly;

        // Attaching is a resize to the attaching client's size (latest wins). The other clients get
        // the ResizeEvent; this one's snapshot already reflects it. Guarded like everything else in
        // here: an attach must always be answered, never left to the client's request timeout. A
        // read-only observer changes neither: its snapshot is at the session's current size.
        if (!readOnly)
        {
            try
            {
                ApplyHistoryRetention(presentation.MaxHistory);
                ApplyPresentation(presentation);
                ApplyResize(presentation.Cols, presentation.Rows);
            }
            catch (Exception ex)
            {
                Reply(sink, requestId, MuxErrorCodes.Internal, $"Preparing the attach failed: {ex.Message}");
                return;
            }
        }

        byte[] json;
        long seq;
        try
        {
            TerminalStateSnapshot snapshot = CaptureSnapshot(maxScrollbackRows);
            seq = snapshot.StreamSeq;
            json = TerminalStateSerializer.ToBytes(snapshot);
        }
        catch (Exception ex)
        {
            Reply(sink, requestId, MuxErrorCodes.Internal, $"Snapshot capture failed: {ex.Message}");
            return;
        }

        // No caller can allow more than one frame carries: past that, MuxFrames.Snapshot throws.
        int limit = Math.Min(maxSnapshotBytes, MuxProtocol.MaxFrameBytes - MuxFrames.SnapshotHeaderBytes);
        if (json.Length > limit)
        {
            Reply(sink, requestId, MuxErrorCodes.SnapshotTooLarge,
                $"Snapshot of session {Id} is {json.Length} bytes; the limit is {limit}.");
            return;
        }

        // Fail safe regardless: an attach must always be answered, never left to the client's timeout.
        MuxOutboundFrame frame;
        MuxOutboundFrame? keyboardFrame = null;
        try
        {
            if (presentation.KittyKeyboardSupportedFlags.HasValue || _keyboardCapabilitySinks.Contains(sink))
                keyboardFrame = AttachKeyboardCapabilities(sink, presentation, readOnly);
            frame = MuxFrames.Snapshot(requestId, Id, seq, json);
        }
        catch (Exception ex)
        {
            keyboardFrame?.Release();
            Reply(sink, requestId, MuxErrorCodes.Internal, $"Snapshot frame could not be built: {ex.Message}");
            return;
        }

        // Reported BEFORE the snapshot is handed over: a client reacting to its snapshot must find the
        // connection already enforcing (or no longer enforcing) read-only for its next input or resize.
        // If the enqueue is refused, the finally in ExecuteAttach reports the real outcome afterwards.
        ReportSubscription(sink, subscribed: true, readOnly);

        bool accepted;
        try
        {
            accepted = (keyboardFrame is null || sink.TryEnqueue(keyboardFrame)) && sink.TryEnqueue(frame);
        }
        finally
        {
            keyboardFrame?.Release();
            frame.Release();
        }
        if (!accepted)
        {
            // A sink that refuses a frame is gone (Broadcast drops it the same way).
            if (_subscribers.Remove(sink)) DropRefusingSink(sink);
            return;
        }

        if (!_subscribers.Contains(sink)) _subscribers.Add(sink);
        _attachRequestIds[sink] = requestId;
        _snapshotLimits[sink] = (maxScrollbackRows, limit);
        EndLag(sink); // a re-attach's snapshot brings a lagging subscriber back in step as a resync would
        if (presentation.SupportsSixelScrolling) _sixelLayoutSinks.Add(sink);
        else _sixelLayoutSinks.Remove(sink);
        if (presentation.KittyKeyboardSupportedFlags.HasValue) _keyboardCapabilitySinks.Add(sink);

        // The kitty flag is recorded only once the subscription has taken effect: a refused or failed
        // attach changes no client's say in the AND. A re-attach as an observer gives its say up.
        if (readOnly)
        {
            _readOnlySinks.Add(sink);
            _kittyBySink.Remove(sink);
        }
        else
        {
            _readOnlySinks.Remove(sink);
            _kittyBySink[sink] = presentation;
            Volatile.Write(ref _detachedByUser, 0); // a read-only peek must not undo a deliberate detach (spec §7.7)
            _undecidedDrop = null;                  // decided: a dropped sink's late detach no longer has a say
        }

        RecomputeKitty();
        PublishAttachedCount();
        if (IsExited) Offer(sink, ExitedFrame());
    }

    /// <summary>
    /// Parse thread: the screen and the status are taken together, between two chunks, so they agree. Every path
    /// answers; an exited session that is still listed answers with its last screen.
    /// </summary>
    private void ExecuteReadScreen(IMuxFrameSink sink, long requestId, int maxScrollbackRows, int maxSnapshotBytes, bool hasActiveChildProcesses)
    {
        if (IsFaulted)
        {
            Reply(sink, requestId, MuxErrorCodes.Internal, $"Session {Id} is faulted; its state no longer tracks the child.");
            return;
        }

        byte[] json;
        try
        {
            // No Kitty or iTerm2 images: readScreen's readers (the agent host, the CLI) read text and have no renderer for
            // them. Left out of the export, their bytes are never copied on this thread, and cannot push the read toward its
            // size limit. SIXEL stays, as before #838.
            json = TerminalStateSerializer.ToBytes(CaptureSnapshot(maxScrollbackRows, includeImages: false));
        }
        catch (Exception ex)
        {
            Reply(sink, requestId, MuxErrorCodes.Internal, $"Snapshot capture failed: {ex.Message}");
            return;
        }

        // The cap bounds what one read costs: the capture, the base64 reply, and the caller's decode.
        if (json.Length > maxSnapshotBytes)
        {
            Reply(sink, requestId, MuxErrorCodes.SnapshotTooLarge,
                $"The screen of session {Id} is {json.Length} bytes; the limit is {maxSnapshotBytes}. Ask for fewer scrollback rows.");
            return;
        }

        MuxOutboundFrame frame;
        try
        {
            bool exited = IsExited;
            frame = MuxFrames.Response(new MuxResponse
            {
                Id = requestId,
                Result = MuxFrames.ToElement(new ReadScreenResult
                {
                    Snapshot = json,
                    Running = !exited,
                    ExitCode = ExitCode,
                    HasActiveChildProcesses = !exited && hasActiveChildProcesses,
                    AttachedClients = AttachedClients,
                    InteractiveClients = sink.WantsSessionEvents ? InteractiveClients : null, // v2 only, as in sessionInfo
                    Title = Title,
                    Cwd = Cwd,
                    LastOutputUnixMs = LastOutputUnixMs,
                }, MuxJsonContext.Default.ReadScreenResult),
            }).MarkBulk(); // charged as the snapshot it carries: never against the connection's stream budget
        }
        catch (Exception ex)
        {
            Reply(sink, requestId, MuxErrorCodes.Internal, $"The screen reply could not be built: {ex.Message}");
            return;
        }

        Offer(sink, frame);
    }

    /// <summary>Parse thread only. A read-only observer does not count: it must not make a GUI abandon its own shell (spec §3).</summary>
    private bool HasOtherInteractiveSubscriber(IMuxFrameSink sink) =>
        _subscribers.Any(s => !ReferenceEquals(s, sink) && !_readOnlySinks.Contains(s));

    /// <summary>
    /// Parse thread only, for a sink just removed from <see cref="_subscribers"/>: drops its per-sink
    /// state and tells it. Every removal path (detach, a sink dropped for refusing a frame) ends here,
    /// so this is also where the sink leaves the kitty AND.
    /// </summary>
    private void Forget(IMuxFrameSink sink)
    {
        _readOnlySinks.Remove(sink);
        _keyboardCapabilitySinks.Remove(sink);
        _sixelLayoutSinks.Remove(sink);
        _attachRequestIds.Remove(sink);
        _snapshotLimits.Remove(sink);
        if (!EndLag(sink)) CancelCatchUp(sink); // not lagging, but a resync snapshot of this session may still be on its way to it
        if (_kittyBySink.Remove(sink)) RecomputeKitty();
        ReportSubscription(sink, subscribed: false, readOnly: false);
    }

    /// <summary>
    /// Parse thread only, for a sink just removed from <see cref="_subscribers"/> because it refused a
    /// frame (a broadcast, or its own re-attach's snapshot). A connection refuses once it has closed,
    /// and that is not a detach. If this removal left no interactive subscriber, it is the departure
    /// that decides <see cref="DetachedByUser"/>, but it cannot say whether the user meant it. The
    /// sink's own detach can (<see cref="DecideForDroppedSink"/>), so the decision waits for it.
    /// </summary>
    private void DropRefusingSink(IMuxFrameSink sink)
    {
        bool wasInteractive = !_readOnlySinks.Contains(sink);
        long attachRequestId = _attachRequestIds.GetValueOrDefault(sink);
        Forget(sink);
        if (wasInteractive && !HasOtherInteractiveSubscriber(sink)) _undecidedDrop = (sink, attachRequestId);
        PublishAttachedCount();
    }

    /// <summary>
    /// Parse thread only: a detach for a sink that is no longer subscribed. A client that detaches
    /// and then hangs up posts its detach before it closes, but an item queued ahead of the detach
    /// can broadcast after the close and drop the sink first (<see cref="DropRefusingSink"/>). If that
    /// drop emptied the session, this detach is the one that says what kind of departure it was: a
    /// user detach sets <see cref="DetachedByUser"/>, and the connection's own close-time detach
    /// leaves it clear (spec §7.7). A detach naming an attach the dropped subscription had superseded
    /// is stale, as it would have been for a live subscriber.
    /// </summary>
    private void DecideForDroppedSink(IMuxFrameSink sink, bool userDetached, long? attachRequestId)
    {
        if (_undecidedDrop is not { } drop || !ReferenceEquals(drop.Sink, sink)) return;
        if (attachRequestId is long undone && drop.AttachRequestId > undone) return;
        _undecidedDrop = null;
        Volatile.Write(ref _detachedByUser, userDetached ? 1 : 0);
    }

    /// <summary>
    /// Parse thread only: every subscriber leaves at once (fault, terminal exit). Nobody is left to
    /// decide the kitty flag, so it keeps its last value and there is nothing to recompute.
    /// </summary>
    private void ForgetAll()
    {
        foreach (IMuxFrameSink sink in _subscribers)
        {
            ReportSubscription(sink, subscribed: false, readOnly: false);

            // Every one of them, not only the lagging: a resync snapshot already handed over may still be on its way to
            // a subscriber that no longer lags, and nobody waits for it once the subscription is gone.
            CancelCatchUp(sink);
        }

        _subscribers.Clear();
        _readOnlySinks.Clear();
        _attachRequestIds.Clear();
        _snapshotLimits.Clear();
        _laggingSinks.Clear();
        _kittyBySink.Clear();
        _keyboardCapabilitySinks.Clear();
        _sixelLayoutSinks.Clear();
    }

    private void ReportSubscription(IMuxFrameSink sink, bool subscribed, bool readOnly)
    {
        // The sink is arbitrary code on the parse thread (a connection in production); a throw must
        // not abandon the item that called it halfway through its bookkeeping.
        try { sink.OnSubscriptionState(Id, subscribed, readOnly); }
        catch (Exception ex) { Log($"[Mux] session {Id}: reporting a subscription failed: {ex.Message}"); }
    }

    /// <summary>Chosen row high-water limit; page granularity and the cell-byte ceiling can retain fewer rows.</summary>
    public int HistoryRetentionRows => Volatile.Read(ref _historyRetentionRows);

    private void ApplyHistoryRetention(int? requested)
    {
        if (requested is not int rows || rows < 0) return;
        int bounded = Math.Min(rows, _maxHistoryLimit);
        if (bounded <= _historyRetentionRows) return;
        _buffer.MaxHistory = bounded;
        Volatile.Write(ref _historyRetentionRows, bounded);
    }

    private static float InitialCellMetric(float? value, float fallback) =>
        value is float metric && float.IsFinite(metric) && metric > 0 ? metric : fallback;

    /// <summary>
    /// The session-wide fields: the latest client wins. Not <see cref="MuxPresentation.KittyKeyboardEnabled"/>,
    /// which is each interactive client's own (<see cref="RecordKitty"/>, <see cref="RecomputeKitty"/>).
    /// </summary>
    private void ApplyPresentation(MuxPresentation presentation)
    {
        float width = float.IsFinite(presentation.CellWidthPx) && presentation.CellWidthPx > 0 ? presentation.CellWidthPx : _parser.CellWidth;
        float height = float.IsFinite(presentation.CellHeightPx) && presentation.CellHeightPx > 0 ? presentation.CellHeightPx : _parser.CellHeight;
        if (RequiredSixelRasterPolicy != 0)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
        }
        // Compare the immutable value pair exactly: subpixel changes can cross a cell-count ceiling.
        var size = new SixelCellSize(width, height);
        if (_parser.SixelCellSizeOverride != size)
        {
            _parser.SixelCellSizeOverride = size;
            _sixelCellSizePending = true;
            try { (_session as ITerminalRecordingCellMetrics)?.SetRecordingCellMetrics(width, height); }
            catch (Exception ex) { Log($"[Mux] session {Id}: recording cell metrics failed: {ex.Message}"); }
        }
        if (float.IsFinite(presentation.CellWidthPx) && presentation.CellWidthPx > 0) _parser.CellWidth = presentation.CellWidthPx;
        if (float.IsFinite(presentation.CellHeightPx) && presentation.CellHeightPx > 0) _parser.CellHeight = presentation.CellHeightPx;
        ApplyHostColors(presentation.DefaultFg, presentation.DefaultBg, presentation.CursorColor,
            presentation.SelectionFg, presentation.SelectionBg, presentation.AnsiPalette);
    }

    private void ApplyHostColors(uint? foreground, uint? background, uint? cursor,
        uint? selectionForeground, uint? selectionBackground, uint[]? palette)
    {
        var theme = new TerminalTheme();
        if (foreground is uint fg) theme.Foreground = TermColor.FromUint(fg);
        if (background is uint bg) theme.Background = TermColor.FromUint(bg);
        if (cursor is uint cursorValue) theme.CursorColor = TermColor.FromUint(cursorValue);
        theme.SelectionForeground = selectionForeground is uint sf ? TermColor.FromUint(sf) : null;
        theme.SelectionBackground = selectionBackground is uint sb ? TermColor.FromUint(sb) : null;
        if (palette is { Length: 16 })
            for (int i = 0; i < 16; i++) theme.SetAnsiColor(i % 8, i >= 8, TermColor.FromUint(palette[i]));
        _buffer.Theme = theme;
        _parser.DefaultForeground = foreground is uint f ? TermColor.FromUint(f) : null;
        _parser.DefaultBackground = background is uint b ? TermColor.FromUint(b) : null;
    }

    /// <summary>
    /// Parse thread only: a presentation-carrying resize replaces its sender's kitty flag; call
    /// <see cref="RecomputeKitty"/> after. Only an interactive subscriber has a say: a read-only
    /// observer's resize is dropped by its connection, but the session does not rely on that, and a
    /// sender that is not subscribed (yet, or any more) would leave an entry nothing removes.
    /// </summary>
    private void RecordKitty(IMuxFrameSink sink, MuxPresentation presentation)
    {
        if (!_subscribers.Contains(sink) || _readOnlySinks.Contains(sink)) return;
        _kittyBySink[sink] = presentation;
        if (!presentation.SupportsSixelScrolling) _sixelLayoutSinks.Remove(sink);
        else if (_sixelLayoutSinks.Add(sink)) _sixelCellSizePending = true;
        if (presentation.KittyKeyboardSupportedFlags.HasValue && _keyboardCapabilitySinks.Add(sink))
            _keyboardCapabilitiesPending = true; // The first opt-in resize also needs the current ceiling.
    }

    /// <summary>
    /// Parse thread only. The parser answers a kitty query with flags 0 unless every interactive
    /// client can speak the protocol, so a text client (which presents false) turns it off only while
    /// it is attached (Phase 4 spec §4 item 5). With no interactive subscriber the last value stays:
    /// nobody is typing, and the next interactive attach decides again.
    /// </summary>
    private void RecomputeKitty()
    {
        var (any, enabled, flags) = KittyCapabilities();
        if (!any) return;
        _parser.KittyKeyboardEnabled = enabled;
        // modifyOtherKeys has its own ceiling on the same ordered capability frame (#829): a GUI
        // sharing the session with a client that cannot encode it must stop encoding it too, or
        // a child trusting the level-0 query reply would still receive CSI 27 sequences.
        bool modifyOtherKeys = ModifyOtherKeysCapability();
        if (_buffer.Modes.ModifyOtherKeys.IsSupported != modifyOtherKeys)
        {
            _buffer.Modes.ModifyOtherKeys.SetSupported(modifyOtherKeys);
            _keyboardCapabilitiesPending = true;
        }
        if (_buffer.Modes.KittyKeyboard.SupportedFlagMask == flags) return;
        _buffer.Modes.KittyKeyboard.SetSupportedFlags(flags);
        // Critical protocol state is separate from advisory, throttled sharing events.
        // Pending resize bursts are already coalesced per sender in PostResize.
        _keyboardCapabilitiesPending = true;
    }

    /// <summary>
    /// Parse thread only. modifyOtherKeys is supported only while every interactive client encodes
    /// it, the same AND the kitty enable flag uses (#829), optionally replacing one client's
    /// presentation before an attach commits. With no interactive client the last value stays.
    /// </summary>
    private bool ModifyOtherKeysCapability(IMuxFrameSink? replacing = null, MuxPresentation? presentation = null, bool readOnly = false)
    {
        bool any = false, enabled = true;
        foreach (IMuxFrameSink sink in _subscribers)
        {
            if (ReferenceEquals(sink, replacing) || _readOnlySinks.Contains(sink) || !_kittyBySink.TryGetValue(sink, out var value)) continue;
            any = true;
            enabled &= value.ModifyOtherKeysEnabled == true;
        }
        if (presentation is not null && !readOnly)
        {
            any = true;
            enabled &= presentation.ModifyOtherKeysEnabled == true;
        }
        return any ? enabled : _buffer.Modes.ModifyOtherKeys.IsSupported;
    }

    /// <summary>Current intersection, optionally replacing one client's presentation before an attach commits.</summary>
    private (bool Any, bool Enabled, int Flags) KittyCapabilities(IMuxFrameSink? replacing = null, MuxPresentation? presentation = null, bool readOnly = false)
    {
        bool any = false, enabled = true;
        int flags = KittyKeyboardState.SupportedFlags;
        foreach (IMuxFrameSink sink in _subscribers)
        {
            if (ReferenceEquals(sink, replacing) || _readOnlySinks.Contains(sink) || !_kittyBySink.TryGetValue(sink, out var value)) continue;
            any = true;
            enabled &= value.KittyKeyboardEnabled;
            flags &= Math.Max(0, value.KittyKeyboardSupportedFlags ?? KittyKeyboardState.FlagDisambiguateEscapeCodes);
        }
        if (presentation is not null && !readOnly)
        {
            any = true;
            enabled &= presentation.KittyKeyboardEnabled;
            flags &= Math.Max(0, presentation.KittyKeyboardSupportedFlags ?? KittyKeyboardState.FlagDisambiguateEscapeCodes);
        }
        if (!any) return (false, _parser.KittyKeyboardEnabled, _buffer.Modes.KittyKeyboard.SupportedFlagMask);
        return (true, enabled, enabled ? flags : 0);
    }

    /// <summary>
    /// Attaching clients that explicitly advertise a keyboard mask receive it before their snapshot.
    /// Only this sink sees the prospective facts; existing subscribers change after the snapshot is accepted.
    /// This handshake is opt-in via the mask field, including for a peer using the legacy protocol version.
    /// </summary>
    private MuxOutboundFrame AttachKeyboardCapabilities(IMuxFrameSink sink, MuxPresentation presentation, bool readOnly)
    {
        var (_, _, flags) = KittyCapabilities(sink, presentation, readOnly);
        return KeyboardCapabilitiesFrame(flags, ModifyOtherKeysCapability(sink, presentation, readOnly));
    }

    private MuxOutboundFrame KeyboardCapabilitiesFrame(int flags, bool modifyOtherKeys) => MuxFrames.Notification(new MuxNotification
    {
        Method = MuxMethods.KeyboardCapabilities,
        Params = MuxFrames.ToElement(new KeyboardCapabilitiesNotification { SessionId = Id, SupportedFlags = flags, ModifyOtherKeysSupported = modifyOtherKeys },
            MuxJsonContext.Default.KeyboardCapabilitiesNotification),
    });

    /// <summary>Parse thread, between work items and before resize/output. Never recursively broadcast from Forget.</summary>
    private void FlushKeyboardCapabilities()
    {
        while (_keyboardCapabilitiesPending)
        {
            _keyboardCapabilitiesPending = false;
            if (IsFaulted || _keyboardCapabilitySinks.Count == 0) return;
            Broadcast(KeyboardCapabilitiesFrame(_buffer.Modes.KittyKeyboard.SupportedFlagMask, _buffer.Modes.ModifyOtherKeys.IsSupported), _keyboardCapabilitySinks.Contains);
            // A refusing sink may change the intersection again. Publish that before the next item.
        }
    }

    private void FlushSixelCellSize()
    {
        if (!_sixelCellSizePending) return;
        _sixelCellSizePending = false;
        if (IsFaulted || _sixelLayoutSinks.Count == 0) return;
        Broadcast(MuxFrames.Notification(new MuxNotification
        {
            Method = MuxMethods.SixelCellSize,
            Params = MuxFrames.ToElement(new SixelCellSizeNotification
            {
                SessionId = Id,
                CellWidthPx = _parser.SixelCellWidthPx ?? 10,
                CellHeightPx = _parser.SixelCellHeightPx ?? 20,
            }, MuxJsonContext.Default.SixelCellSizeNotification),
        }), _sixelLayoutSinks.Contains);
    }

    private void ApplyResize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0 || (cols == _buffer.Cols && rows == _buffer.Rows)) return;
        FlushKeyboardCapabilities();
        FlushSixelCellSize();

        // Buffer, then event, then child: bytes the child writes after learning the new size sort
        // after the event every client applies it at.
        _buffer.Resize(cols, rows);
        Volatile.Write(ref _cols, cols);
        Volatile.Write(ref _rows, rows);

        // Never while faulted: the offset has moved on without Output frames, so an event at it
        // would read as a gap (EnterFaulted already dropped every subscriber; this is the belt).
        // Nor to a lagging subscriber: the event sits at an offset its stream never reaches, and its resync carries the size.
        if (_subscribers.Count > 0 && !IsFaulted) Broadcast(MuxFrames.ResizeEvent(Id, Interlocked.Read(ref _rawOffset), cols, rows), FollowingOnly());
        if (IsExited) return;

        // The buffer and every client have already moved to the new size, so a child that fails to
        // learn it (a native transport gone bad) is logged, not propagated: propagating would leave
        // an attach unanswered and the mux half-resized for no gain - the size cannot be un-sent.
        try
        {
            _session.Resize(cols, rows);
        }
        catch (Exception ex)
        {
            Log($"[Mux] session {Id}: the child's Resize({cols}x{rows}) failed: {ex.Message}");
            return;
        }

        if (_parser.InBandResizeReportsEnabled)
        {
            _parser.SendInBandResize(rows, cols,
                (int)Math.Round(cols * _parser.CellWidth), (int)Math.Round(rows * _parser.CellHeight));
        }
    }

    /// <summary>Parse thread only. Offers <paramref name="frame"/> to every subscriber <paramref name="to"/> accepts (all when null); a refusing sink is dropped.</summary>
    private void Broadcast(MuxOutboundFrame frame, Func<IMuxFrameSink, bool>? to = null)
    {
        try
        {
            for (int i = _subscribers.Count - 1; i >= 0; i--)
            {
                IMuxFrameSink sink = _subscribers[i];
                if (to is not null && !to(sink)) continue;
                if (!sink.TryEnqueue(frame))
                {
                    _subscribers.RemoveAt(i);
                    DropRefusingSink(sink);
                }
            }
        }
        finally
        {
            frame.Release();
        }
    }

    /// <summary>The filter for a frame that sits at a stream position: every subscriber when none lags (null), else those that follow the stream.</summary>
    private Func<IMuxFrameSink, bool>? FollowingOnly() => _laggingSinks.Count == 0 ? null : sink => !_laggingSinks.ContainsKey(sink);

    /// <summary>
    /// Parse thread only: one chunk's Output frame (or a FileTransfer frame that precedes it), at stream offset
    /// <paramref name="seq"/>, to every subscriber that follows the stream. One that has no room for it and can be resynchronised starts lagging instead of being dropped
    /// (<see cref="IMuxFrameSink.OfferOutput"/>): a window that parses more slowly than this session produces would
    /// otherwise lose every pane on its connection (Phase 1 spec §7, 2026-12-04).
    /// </summary>
    private void BroadcastOutput(MuxOutboundFrame frame, long seq)
    {
        try
        {
            for (int i = _subscribers.Count - 1; i >= 0; i--)
            {
                IMuxFrameSink sink = _subscribers[i];
                if (_laggingSinks.Count > 0 && _laggingSinks.ContainsKey(sink)) continue;
                switch (sink.OfferOutput(frame, this, _lagToken + 1))
                {
                    case MuxOfferResult.Accepted:
                        break;
                    case MuxOfferResult.Lagging:
                        _laggingSinks[sink] = (++_lagToken, seq);
                        break;
                    default:
                        _subscribers.RemoveAt(i);
                        DropRefusingSink(sink);
                        break;
                }
            }
        }
        finally
        {
            frame.Release();
        }
    }

    /// <summary>
    /// A lagging subscriber has written everything it had queued when it refused the output frame offered with
    /// <paramref name="token"/>. Any thread (a connection's sender); the resync itself runs on the parse thread, between
    /// two chunks. A token that is no longer the subscriber's (it left, re-attached, or was resynchronised at the exit)
    /// does nothing.
    /// </summary>
    void IMuxLagObserver.OnCaughtUp(IMuxFrameSink sink, long token) =>
        EnqueueControl(() =>
        {
            if (_laggingSinks.TryGetValue(sink, out (long Token, long FromOffset) lag) && lag.Token == token) Resync(sink, announceExit: true);
        });

    /// <summary>
    /// Parse thread only: the one way a subscriber stops lagging without its callback having been what ended it. The
    /// sink is told, so it does not go on counting this session among those waiting on it.
    /// </summary>
    private bool EndLag(IMuxFrameSink sink)
    {
        if (!_laggingSinks.Remove(sink)) return false;
        CancelCatchUp(sink);
        return true;
    }

    private void CancelCatchUp(IMuxFrameSink sink)
    {
        try { sink.CancelCatchUp(this); }
        catch (Exception ex) { Log($"[Mux] session {Id}: cancelling a catch-up wait failed: {ex.Message}"); }
    }

    /// <summary>Tests: how many subscribers are lagging, read on the parse thread after every control item queued before it.</summary>
    internal Task<int> LaggingSubscribersForTestAsync() => InvokeAsync(() => _laggingSinks.Count);

    private void ResyncAllLagging()
    {
        if (_laggingSinks.Count == 0) return;
        foreach (IMuxFrameSink sink in _laggingSinks.Keys.ToArray()) Resync(sink, announceExit: false); // the caller broadcasts the exit
    }

    /// <summary>
    /// Parse thread only: brings a lagging subscriber back in step with a snapshot of the state now, as its attach
    /// allowed one (same scrollback rows, same size limit), in a Snapshot frame with <see cref="MuxProtocol.ResyncRequestId"/>.
    /// The output it missed is not sent: this session's buffer already holds what it amounted to. Unlike an attach, it
    /// resizes nothing and changes no subscription. A subscriber that cannot be given the snapshot ends as a too-slow
    /// client did before resync existed; one that only has no room for it now (<see cref="IMuxFrameSink.OfferResync"/>)
    /// goes on lagging and is given a new one later. <paramref name="announceExit"/>: a subscriber whose resync waited
    /// past the child's exit was not sent <c>exited</c> then, and gets it here, after its final screen.
    /// <paramref name="last"/>: the session is ending, so there is no later; the sink takes the snapshot whatever room
    /// it has, on the resync account.
    /// </summary>
    private void Resync(IMuxFrameSink sink, bool announceExit, bool last = false)
    {
        // At the exit the sink's callback has not come yet, and the lag is over all the same. Its wait is not cancelled
        // here, though: the offer below takes that wait's place on the sink (IMuxFrameSink.OfferResync), so a connection
        // that has stood still since the lag began goes on being timed from then. A sink that is dropped instead is told
        // by Forget.
        if (!_laggingSinks.Remove(sink, out (long Token, long FromOffset) lag)) return;
        if (BuildResyncFrame(sink, out long seq) is not { } frame) return;

        MuxOfferResult result;
        try { result = OfferResyncFrame(sink, frame, last); }
        finally { frame.Release(); }
        if (result == MuxOfferResult.Lagging)
        {
            _laggingSinks[sink] = (++_lagToken, lag.FromOffset); // the same lag, waiting again
            return;
        }

        if (result != MuxOfferResult.Accepted)
        {
            // A sink that refuses a frame is gone (Broadcast drops it the same way).
            if (_subscribers.Remove(sink)) DropRefusingSink(sink);
            return;
        }

        if (announceExit && IsExited) Offer(sink, ExitedFrame());
        ReportResync(seq, Math.Max(0, seq - lag.FromOffset));
    }

    /// <summary>
    /// Parse thread only: the Snapshot frame a resync of <paramref name="sink"/> sends, at stream offset
    /// <paramref name="seq"/>. Null when it cannot be built or is over the size its attach allowed: the sink has then been
    /// dropped as too slow.
    /// </summary>
    private MuxOutboundFrame? BuildResyncFrame(IMuxFrameSink sink, out long seq)
    {
        seq = 0;
        try
        {
            (int rows, int limit) = _snapshotLimits[sink];
            TerminalStateSnapshot snapshot = CaptureSnapshot(rows);
            seq = snapshot.StreamSeq;
            byte[] json = TerminalStateSerializer.ToBytes(snapshot);
            if (json.Length > limit) throw new InvalidOperationException($"the snapshot is {json.Length} bytes; the limit is {limit}");
            return MuxFrames.Snapshot(MuxProtocol.ResyncRequestId, Id, seq, json);
        }
        catch (Exception ex)
        {
            Log($"[Mux] session {Id}: a client that fell behind the output could not be resynchronised ({ex.Message}); dropping it as too slow");
            if (_subscribers.Remove(sink)) DropRefusingSink(sink);
            try { sink.DropAsTooSlow(); }
            catch (Exception drop) { Log($"[Mux] session {Id}: dropping a too-slow client failed: {drop.Message}"); }
            return null;
        }
    }

    /// <summary>A resync snapshot waits for room (<see cref="IMuxFrameSink.OfferResync"/>); the last one of an ending session cannot, and is taken whatever the room.</summary>
    private MuxOfferResult OfferResyncFrame(IMuxFrameSink sink, MuxOutboundFrame frame, bool last) =>
        sink.OfferResync(frame, this, _lagToken + 1, final: last);

    /// <summary>Reported, not silent: the client's window skipped output. Bounded, because a long flood resyncs several times a second.</summary>
    private void ReportResync(long seq, long skippedBytes)
    {
        _resyncsSinceLog++;
        _resyncBytesSinceLog += skippedBytes;
        long now = Environment.TickCount64;
        if (now - _resyncLoggedAtMs < ResyncLogIntervalMs) return;
        Log($"[Mux] session {Id}: a client fell behind the output and was resynchronised by snapshot at stream offset {seq} ({_resyncsSinceLog} resync(s), {_resyncBytesSinceLog} stream bytes not sent to it, since the last report)");
        _resyncLoggedAtMs = now;
        _resyncsSinceLog = 0;
        _resyncBytesSinceLog = 0;
    }

    /// <summary>
    /// Parse thread only. From here the offset advances with no Output frames (a faulted parser no
    /// longer tracks the child), so every subscriber must hear an explicit end - never a silent gap,
    /// which a client can only read as corruption of the whole connection. Each gets a
    /// <see cref="MuxMethods.Faulted"/> notification and is dropped; a later attach is refused.
    /// </summary>
    private void EnterFaulted(string reason)
    {
        if (Interlocked.Exchange(ref _faulted, 1) != 0 || _subscribers.Count == 0) return;
        try
        {
            MuxOutboundFrame frame = MuxFrames.Notification(new MuxNotification
            {
                Method = MuxMethods.Faulted,
                Params = MuxFrames.ToElement(new FaultedNotification { SessionId = Id, Message = reason }, MuxJsonContext.Default.FaultedNotification),
            });
            try
            {
                foreach (IMuxFrameSink sink in _subscribers) sink.TryEnqueue(frame);
            }
            finally
            {
                frame.Release();
            }
        }
        catch (Exception ex)
        {
            Log($"[Mux] session {Id}: announcing the fault failed: {ex.Message}");
        }
        finally
        {
            ForgetAll();
            PublishAttachedCount();
        }
    }

    private MuxOutboundFrame ExitedFrame() =>
        MuxFrames.Notification(new MuxNotification
        {
            Method = MuxMethods.Exited,
            Params = MuxFrames.ToElement(
                new ExitedNotification { SessionId = Id, ExitCode = Volatile.Read(ref _exitCode) },
                MuxJsonContext.Default.ExitedNotification),
        });

    private void ReplySessionExited(IMuxFrameSink sink, long requestId) =>
        Reply(sink, requestId, MuxErrorCodes.SessionExited, $"Session {Id} has exited; it cannot be attached.");

    private static void Reply(IMuxFrameSink sink, long requestId, string code, string message) =>
        Offer(sink, MuxFrames.Response(new MuxResponse
        {
            Id = requestId,
            Error = new MuxError { Code = code, Message = message },
        }));

    private static void Offer(IMuxFrameSink sink, MuxOutboundFrame frame)
    {
        try { sink.TryEnqueue(frame); }
        finally { frame.Release(); }
    }

    /// <summary>
    /// Parse thread only. A changed pair (attached, interactive) is a session change (spec §4; Phase 4
    /// spec §4 item 9), so the same sink re-attaching ReadOnly → Shared is one although the attached
    /// count stays. Read-only observers count in <c>attached</c>: the number of connected clients, the
    /// same figure <c>listSessions</c> reports; <c>interactive</c> leaves them out.
    /// </summary>
    private void PublishAttachedCount()
    {
        int count = _subscribers.Count;
        int interactive = count - _readOnlySinks.Count; // read-only sinks are always subscribers too
        Volatile.Write(ref _attached, count);
        Volatile.Write(ref _interactive, interactive);
        if (count != _lastPublishedAttached || interactive != _lastPublishedInteractive)
        {
            _lastPublishedAttached = count;
            _lastPublishedInteractive = interactive;
            MarkSessionChanged();
        }
    }

    /// <summary>Parse thread only (every caller runs inside an item: attach/detach, the parser's OSC callbacks).</summary>
    private void MarkSessionChanged() => _sessionChangePending = true;

    /// <summary>Milliseconds until a pending change may be sent; 0 = now.</summary>
    private int SessionChangeWaitMs()
    {
        long due = _lastSessionChangeSentMs + _sessionChangedIntervalMs - Environment.TickCount64;
        return due <= 0 ? 0 : (int)Math.Min(due, int.MaxValue);
    }

    /// <summary>
    /// Parse thread only. Sends the session's current facts to every v2 subscriber. The interval is
    /// measured from AFTER the handover, not before the frame is built: building can take tens of
    /// milliseconds (the first serialization, a loaded machine), and stamping first let the next
    /// notification reach a sink less than one interval after this one.
    /// </summary>
    private void FlushSessionChanged()
    {
        _sessionChangePending = false;
        try
        {
            if (IsFaulted || !_subscribers.Exists(static s => s.WantsSessionEvents)) return;
            if (BuildNotification(MuxMethods.SessionChanged, new SessionChangedNotification
            {
                SessionId = Id,
                AttachedClients = _subscribers.Count,
                InteractiveClients = _interactive, // parse thread: its only writer
                Title = Title,
                Cwd = Cwd,
            }, MuxJsonContext.Default.SessionChangedNotification) is not { } frame) return;

            Broadcast(frame, static sink => sink.WantsSessionEvents);
        }
        finally
        {
            _lastSessionChangeSentMs = Environment.TickCount64;
        }
    }

    /// <summary>Parse thread only: <c>killed</c> goes to every v2 subscriber except the killer, which already knows.</summary>
    private void SendKilled()
    {
        if (BuildNotification(MuxMethods.Killed,
                new KilledNotification { SessionId = Id, ByClientKind = Volatile.Read(ref _killedByKind) },
                MuxJsonContext.Default.KilledNotification) is not { } frame) return;

        IMuxFrameSink? killer = Volatile.Read(ref _killedBy);
        Broadcast(frame, sink => sink.WantsSessionEvents && !ReferenceEquals(sink, killer));
    }

    /// <summary>Never throws (parse thread): a notification that cannot be built is logged and skipped.</summary>
    private MuxOutboundFrame? BuildNotification<T>(string method, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return MuxFrames.Notification(new MuxNotification { Method = method, Params = MuxFrames.ToElement(value, typeInfo) });
        }
        catch (Exception ex)
        {
            Log($"[Mux] session {Id}: building {method} failed: {ex.Message}");
            return null;
        }
    }

    private void Unsubscribe()
    {
        if (Interlocked.Exchange(ref _unsubscribed, 1) != 0) return;
        _byteOutput.OnRawOutputReceived -= _onRawOutput;
        _session.OnOutputReceived -= _onStringOutput;
        _session.OnExit -= _onExit;
        _session.RecordingFailed -= OnRecordingFailed;
    }

    /// <summary>Completes waiters on items that will never run (flush barriers, invokes).</summary>
    private void DrainAfterStop()
    {
        while (_control.TryTake(out WorkItem item) || _data.TryTake(out item))
        {
            item.OnDropped?.Invoke();
        }
    }

    /// <summary>Never throws: it is called from the parse thread's own catch blocks, where a throwing logger would escape the thread.</summary>
    private void Log(string message)
    {
        // The host's logger is arbitrary code running on the parse thread; a logger that throws
        // (disk full, closed sink) must not fault the session it is only reporting on.
        try { _log?.Invoke(message); }
        catch (Exception) { /* deliberately swallowed - see above */ }
    }

    private enum WorkKind : byte { Data, Action, Exit }

    private readonly struct WorkItem
    {
        private WorkItem(WorkKind kind, byte[]? data, Action? action, Action? onDropped, int? exitCode, bool terminal)
        {
            Kind = kind;
            Data = data;
            Action = action;
            OnDropped = onDropped;
            ExitCode = exitCode;
            Terminal = terminal;
        }

        public WorkKind Kind { get; }
        public byte[]? Data { get; }
        public Action? Action { get; }
        public Action? OnDropped { get; }
        public int? ExitCode { get; }
        public bool Terminal { get; }

        public static WorkItem ForData(byte[] data) => new(WorkKind.Data, data, null, null, null, false);
        public static WorkItem ForAction(Action action, Action? onDropped = null) => new(WorkKind.Action, null, action, onDropped, null, false);
        public static WorkItem ForExit(int? exitCode, bool terminal = false) => new(WorkKind.Exit, null, null, null, exitCode, terminal);
    }
}
