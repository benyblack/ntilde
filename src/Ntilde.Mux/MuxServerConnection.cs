using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Ntilde.Mux.Contracts;
using Ntilde.Pty;
using Ntilde.Replay;

namespace Ntilde.Mux;

/// <summary>
/// One client: a reader thread that parses and dispatches frames, and a sender thread that drains
/// a byte-budgeted queue. <see cref="TryEnqueue"/> is called from session parse threads and never
/// blocks - overflowing the budget disconnects this client instead (spec §7). Snapshots, and the
/// <c>readScreen</c> replies that carry one (<see cref="MuxOutboundFrame.IsBulk"/>), are accounted
/// apart from the stream budget (<see cref="MuxServerOptions.MaxQueuedSnapshotBytes"/>). A client that
/// accepts a resync (<see cref="HelloParams.Resync"/>) is not disconnected for falling behind a session's
/// output: <see cref="OfferOutput"/> answers <see cref="MuxOfferResult.Lagging"/> and the session brings it
/// back in step with a snapshot once this connection has written what it had queued.
/// </summary>
internal sealed class MuxServerConnection : IMuxFrameSink
{
    /// <summary>Close reason when the peer simply went away: not an error code, so not in MuxErrorCodes.</summary>
    private const string ReasonDisconnected = "disconnected";

    private readonly MuxServer _server;
    private readonly Stream _stream;
    private readonly Thread _readerThread;
    private readonly Thread _senderThread;
    private readonly object _gate = new();
    private readonly Queue<MuxOutboundFrame> _queue = new();

    /// <summary>
    /// Reader thread only: the close-time cleanup list - every session this connection has posted an
    /// attach to and not plainly detached from. A superset of its subscriptions (a refused attach, or
    /// one undone by a detach naming it, stays listed), which is harmless: a detach for a sink that is
    /// not subscribed is a no-op on the session. It is kept on the reader thread rather than learned
    /// from <see cref="OnSubscriptionState"/> because an attach can succeed on the parse thread just
    /// as this connection closes; the detach posted from here queues behind it and so still undoes it.
    /// Nothing else is decided from it: supersession and read-only state belong to the parse thread.
    /// </summary>
    private readonly HashSet<Guid> _attached = new();
    private readonly HashSet<Guid> _recordingSessions = new();
    private readonly HashSet<Guid> _flightSessions = new(); // reader-thread cleanup, including pending enables

    /// <summary>
    /// Sessions this connection is subscribed to read-only. Written only by those sessions' parse
    /// threads (<see cref="OnSubscriptionState"/>), each for its own key; read by the reader thread.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, byte> _readOnlySessions = new();
    private readonly HashSet<(Guid Session, string What)> _readOnlyDropLogged = new(); // reader thread only
    private long _queuedBytes;       // stream frames queued + in flight (everything but bulk frames, and Output frames of a resync client)
    private long _queuedOutputBytes; // Output frames queued + in flight, for a client that accepts a resync: over the budget it lags, it is not dropped
    private bool _resync;            // the hello offered HelloParams.Resync; guarded by _gate, written once before any attach

    /// <summary>
    /// Guarded by <see cref="_gate"/>: <see cref="_queuedOutputBytes"/> by session, for the sessions that have any. A
    /// session's frame is taken even when another session's output has filled the account, while the session itself
    /// has nothing queued or stays within <see cref="QuietSessionShare"/> of the budget: a quiet pane (a prompt and
    /// its newline in two chunks) is not resynchronised because its neighbour floods.
    /// </summary>
    private readonly Dictionary<Guid, long> _queuedOutputBySession = new();

    /// <summary>
    /// The part of <see cref="MuxServerOptions.ClientSendBudgetBytes"/> each session may have queued whatever the
    /// others have (1 MiB of the default 16 MiB), while the account as a whole stays within twice the budget: past
    /// that, however many panes a window has, every session lags like any other.
    /// </summary>
    private const int QuietSessionShare = 16;

    /// <summary>
    /// Guarded by <see cref="_gate"/>: what lagging sessions wait for. Each is due once <see cref="_writtenFrames"/>
    /// reaches its <c>After</c>, the number of frames enqueued when the session's output was refused: everything this
    /// connection had queued then has been written, so the peer is about to be idle and a snapshot is worth sending.
    /// </summary>
    private readonly Queue<(long After, IMuxLagObserver Observer, long Token)> _caughtUp = new();
    private long _enqueuedFrames;    // guarded by _gate
    private long _writtenFrames;     // guarded by _gate; frames the sender has written in full

    /// <summary>
    /// Guarded by <see cref="_gate"/>: resync snapshots queued or in flight, and their bytes. An account of their own
    /// (limit <see cref="MuxServerOptions.MaxQueuedSnapshotBytes"/>, one always taken when it is empty), so a pane being
    /// brought back in step never uses up the room an attach's snapshot or a <c>readScreen</c> reply needs: those end
    /// the connection when they do not fit, and a resync must not be what makes them not fit.
    /// </summary>
    private readonly Dictionary<MuxOutboundFrame, IMuxLagObserver?> _resyncFrames = new(ReferenceEqualityComparer.Instance); // the session each is for; null once that session no longer waits for it
    private long _queuedResyncBytes;

    /// <summary>
    /// What one write hands the transport at most, so a large frame on a slow link still shows progress
    /// (<see cref="_lastProgressTicks"/>). A <see cref="Stream"/> does not report a partial write, so this is the
    /// grain of "progress": a peer that takes less than one slice per <see cref="MuxServerOptions.LaggingClientStallTimeout"/>
    /// (about 0.5 KiB/s at the default) counts as standing still.
    /// </summary>
    private const int WriteSliceBytes = 64 * 1024;

    private long _lastProgressTicks = Environment.TickCount64; // when the transport last took bytes; the sender writes it
    private long _waitingSinceTicks;    // guarded by _gate: when a session began to wait on this connection (IsWaitedOnLocked turned true)
    private long _stallObservedAt = -1; // guarded by _gate: the standstill the last stall check saw while a session waited
    private long _queuedSnapshotBytes; // bulk frames (snapshots, readScreen replies) queued + in flight
    private bool _closed;            // stream closed or closing now; nothing more is accepted
    private bool _closeAfterFlush;   // the queue ends with a final frame; the sender closes after it
    private int _version;
    private bool _byteInput; // reader-thread-only, negotiated before any Input frame
    private string? _closeReason;
    private string _clientKind = string.Empty;

    /// <summary>
    /// The <c>shutdown</c> reply (reader writes, sender reads). The sender raises
    /// <see cref="MuxServer.ShutdownRequested"/> only once this frame is on the wire: the host's
    /// handler disposes the server, whose Abort drops every frame not yet written.
    /// </summary>
    private MuxOutboundFrame? _shutdownReply;

    /// <summary>
    /// Reader and sender each decrement exactly once, from their own outer <c>finally</c>. The one
    /// that reaches zero notifies the server - so a connection whose reader has already exited (a
    /// protocol error) but whose sender is still stuck writing an unread final frame to a stalled
    /// peer stays in <see cref="MuxServer"/>'s registry, and <see cref="MuxServer.Dispose"/> can
    /// still find and abort it instead of leaking an open stream nobody is tracking any more.
    /// </summary>
    private int _activeThreads = 2;

    public MuxServerConnection(MuxServer server, Stream stream)
    {
        _server = server;
        _stream = stream;
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = $"MuxConnRead-{ConnectionId:N}" };
        _senderThread = new Thread(SendLoop) { IsBackground = true, Name = $"MuxConnSend-{ConnectionId:N}" };
    }

    public Guid ConnectionId { get; } = Guid.NewGuid();
    public string? CloseReason => Volatile.Read(ref _closeReason);
    public int ProtocolVersion => Volatile.Read(ref _version);
    public string ClientKind => Volatile.Read(ref _clientKind);

    internal const int MaxClientInstanceIdLength = 64;
    private string? _clientInstanceId;

    /// <summary>The hello's <c>clientInstanceId</c> once this connection has welcomed with one; null otherwise.</summary>
    public string? ClientInstanceId => Volatile.Read(ref _clientInstanceId);

    /// <summary>A v2 peer understands sessionChanged and killed (spec §2); a v1 peer never sees them.</summary>
    public bool WantsSessionEvents => ProtocolVersion >= MuxProtocol.SessionEventsVersion;

    /// <summary>Parse thread of <paramref name="sessionId"/>. The only writer of this connection's read-only state.</summary>
    public void OnSubscriptionState(Guid sessionId, bool subscribed, bool readOnly)
    {
        if (subscribed && readOnly) _readOnlySessions.TryAdd(sessionId, 0);
        else _readOnlySessions.TryRemove(sessionId, out _);
    }

    private bool IsClosing
    {
        get { lock (_gate) return _closed || _closeAfterFlush; }
    }

    /// <summary>Tests: bytes charged to the stream account and to the snapshot account, queued or in flight.</summary>
    internal (long Stream, long Snapshot) QueuedBytesForTest
    {
        get { lock (_gate) return (_queuedBytes + _queuedOutputBytes, _queuedSnapshotBytes + _queuedResyncBytes); }
    }

    public void Start()
    {
        _senderThread.Start();
        _readerThread.Start();
    }

    public bool TryEnqueue(MuxOutboundFrame frame)
    {
        lock (_gate)
        {
            if (_closed || _closeAfterFlush) return false;

            // Two accounts sharing one FIFO queue. Snapshots are charged to their own bound, never
            // to the stream budget: one snapshot can be bigger than the whole budget (10k rows at
            // 200 cols is ~32 MB), and parallel attaches on one GUI connection must not read as a
            // slow client. A readScreen reply carries a snapshot too (up to ~5.6 MB as base64), so it
            // is charged the same way although its kind is Response (IsBulk). Either account takes
            // any frame while it is empty; otherwise the frame must fit what is left of it.
            if (HasRoomLocked(frame))
            {
                EnqueueLocked(frame);
                return true;
            }
        }

        Abort(MuxErrorCodes.ClientTooSlow);
        return false;
    }

    /// <summary>
    /// A session's output frame, on its parse thread. For a client that accepts a resync, output has an account of
    /// its own, with the stream budget as its limit, and running over it is not the end of the connection: the frame is
    /// not taken, and <paramref name="observer"/> is told on the sender thread once every frame queued before this call
    /// has been written. The other stream frames (responses, notifications) keep the stream account to themselves, so a
    /// queue full of output cannot make a small reply read as a slow client. A session with little or no output queued
    /// here is always taken (<see cref="_queuedOutputBySession"/>), so the account can run over by that much per session. A
    /// FileTransfer frame (a <c>t=f</c> file for the output frame that follows it) is offered here too: it stays on
    /// the snapshot account, but a resync client it does not fit lags the same way instead of being disconnected.
    /// </summary>
    public MuxOfferResult OfferOutput(MuxOutboundFrame frame, IMuxLagObserver observer, long token)
    {
        lock (_gate)
        {
            if (_closed || _closeAfterFlush) return MuxOfferResult.Refused;
            if (ChargedAsOutputLocked(frame) || (_resync && frame.Kind == MuxFrameKind.FileTransfer))
            {
                if (HasRoomLocked(frame))
                {
                    EnqueueLocked(frame);
                    return MuxOfferResult.Accepted;
                }

                // The frame's account is not empty (or it would have had room), so a write is still to come and will find this entry.
                NoteWaitBeginsLocked();
                _caughtUp.Enqueue((_enqueuedFrames, observer, token));
                return MuxOfferResult.Lagging;
            }
        }

        return TryEnqueue(frame) ? MuxOfferResult.Accepted : MuxOfferResult.Refused;
    }

    /// <summary>
    /// A lagging session's resync snapshot, on its parse thread. Resync snapshots have an account of their own
    /// (<see cref="_resyncFrames"/>). Several panes of one window can catch up together, and a snapshot that does not
    /// fit beside the resync snapshots still queued is no reason to drop the client (as it is for an attach's,
    /// <see cref="TryEnqueue"/>): it is not taken, and the session is told when everything queued now has been written,
    /// to take a new one then. The last snapshot of a session that is ending (<paramref name="final"/>) cannot wait,
    /// and must not be what ends the connection for the window's other panes either: it is taken over the bound, on
    /// this same account.
    /// </summary>
    public MuxOfferResult OfferResync(MuxOutboundFrame frame, IMuxLagObserver observer, long token, bool final = false)
    {
        lock (_gate)
        {
            if (_closed || _closeAfterFlush) return MuxOfferResult.Refused;

            // This offer answers whatever the session still waited to hear from this connection (the child's exit
            // resynchronises a subscriber before its catch-up callback has come): that entry goes, and the snapshot,
            // or the new entry, stands for the same wait. One wait, so it is timed from where it began: taking the old
            // entry away first and starting anew would give a connection that has stood still since the lag began a
            // whole further timeout.
            bool waited = IsWaitedOnLocked;
            RemoveCatchUpLocked(observer);
            if (!waited) _waitingSinceTicks = Environment.TickCount64;

            if (final || _queuedResyncBytes == 0 || _queuedResyncBytes + frame.Length <= _server.Options.MaxQueuedSnapshotBytes)
            {
                _resyncFrames.Add(frame, observer); // before the enqueue: Account charges by it
                EnqueueLocked(frame);
                return MuxOfferResult.Accepted;
            }

            // No room means a resync snapshot is still queued, so a write is still to come and will find this entry.
            _caughtUp.Enqueue((_enqueuedFrames, observer, token));
            return MuxOfferResult.Lagging;
        }
    }

    /// <summary>
    /// Caller holds <see cref="_gate"/>. A session waits on this connection while it has a catch-up entry or a resync
    /// snapshot that is not written yet: from the refused frame until the snapshot that answers it is on the wire.
    /// </summary>
    private bool IsWaitedOnLocked => _caughtUp.Count > 0 || _resyncFrames.Values.Any(static observer => observer is not null);

    /// <summary>Tests: when the wait a session has on this connection began (<see cref="Environment.TickCount64"/> units), or null when nobody waits on it.</summary>
    internal long? WaitingSinceTicksForTest
    {
        get { lock (_gate) return IsWaitedOnLocked ? _waitingSinceTicks : null; }
    }

    /// <summary>Caller holds <see cref="_gate"/>, before it adds what makes a session wait: a wait that begins now is timed from now, not from the last write of an idle connection.</summary>
    private void NoteWaitBeginsLocked()
    {
        if (!IsWaitedOnLocked) _waitingSinceTicks = Environment.TickCount64;
    }

    /// <summary>
    /// For the server's periodic check (<see cref="MuxServer.DropStalledClients"/>): ends this connection as
    /// <c>client_too_slow</c> when a session is waiting to resynchronise a subscriber on it and the transport has
    /// taken no bytes for <paramref name="timeoutMs"/> of that wait, as seen past that time by two checks in a row: the
    /// first only notes the standstill, so a reader that resumes (a machine waking up, a late tick) has until the next
    /// check to take something. A connection nobody waits on is never dropped here, however idle.
    /// </summary>
    internal bool AbortIfLagStalled(long nowTicks, long timeoutMs)
    {
        long since;
        lock (_gate)
        {
            if (_closed || _closeAfterFlush || !IsWaitedOnLocked)
            {
                _stallObservedAt = -1;
                return false;
            }

            since = Math.Max(Volatile.Read(ref _lastProgressTicks), _waitingSinceTicks);
            bool expired = nowTicks - since >= timeoutMs;
            bool stalled = expired && _stallObservedAt == since;
            _stallObservedAt = expired ? since : -1; // a check before the deadline is no observation of a stall
            if (!stalled) return false;
        }

        SafeLog($"[MuxServer] connection {ConnectionId} has taken no bytes for {(nowTicks - since) / 1000} s while a session waited to resynchronise it; disconnecting it.");
        Abort(MuxErrorCodes.ClientTooSlow);
        return true;
    }

    /// <summary>
    /// A session no longer waits for this connection to catch up (<see cref="IMuxFrameSink.CancelCatchUp"/>): its entries
    /// leave <see cref="_caughtUp"/>, and a resync snapshot of its that is not written yet no longer counts as waited
    /// for, so a pane that detached does not leave the connection open to the stall check on behalf of nobody.
    /// </summary>
    public void CancelCatchUp(IMuxLagObserver observer)
    {
        lock (_gate)
        {
            // A resync snapshot of that session still queued or in flight stays charged until it is written, but
            // nobody waits for it any more.
            foreach (MuxOutboundFrame frame in _resyncFrames.Where(entry => ReferenceEquals(entry.Value, observer)).Select(static entry => entry.Key).ToArray())
            {
                _resyncFrames[frame] = null;
            }

            RemoveCatchUpLocked(observer);
        }
    }

    /// <summary>Caller holds <see cref="_gate"/>: <paramref name="observer"/>'s entries leave <see cref="_caughtUp"/>; the others keep their order.</summary>
    private void RemoveCatchUpLocked(IMuxLagObserver observer)
    {
        if (_caughtUp.Count == 0) return;
        (long After, IMuxLagObserver Observer, long Token)[] kept = _caughtUp.Where(wait => !ReferenceEquals(wait.Observer, observer)).ToArray();
        if (kept.Length == _caughtUp.Count) return;
        _caughtUp.Clear();
        foreach ((long After, IMuxLagObserver Observer, long Token) wait in kept) _caughtUp.Enqueue(wait); // still in order of After
    }

    /// <summary>The session could not resync this client (<see cref="IMuxFrameSink.DropAsTooSlow"/>): what it was before resync existed.</summary>
    public void DropAsTooSlow() => Abort(MuxErrorCodes.ClientTooSlow);

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private bool ChargedAsOutputLocked(MuxOutboundFrame frame) => _resync && frame.Kind == MuxFrameKind.Output && !frame.IsBulk;

    /// <summary>Caller holds <see cref="_gate"/>. Whether the frame's own account takes it.</summary>
    private bool HasRoomLocked(MuxOutboundFrame frame)
    {
        bool bulk = frame.IsBulk;
        long limit = bulk ? _server.Options.MaxQueuedSnapshotBytes : _server.Options.ClientSendBudgetBytes;
        if (!bulk && ChargedAsOutputLocked(frame))
        {
            if (_queuedOutputBytes + frame.Length <= limit) return true;
            if (!_queuedOutputBySession.TryGetValue(OutputSession(frame), out long own)) return _queuedOutputBytes == 0 || _queuedOutputBytes + frame.Length <= 2 * limit;
            return own + frame.Length <= limit / QuietSessionShare && _queuedOutputBytes + frame.Length <= 2 * limit;
        }

        long queued = bulk ? _queuedSnapshotBytes : _queuedBytes;
        return queued == 0 || queued + frame.Length <= limit;
    }

    /// <summary>The session an Output frame belongs to: the first field of its payload (<see cref="MuxFrames.Output"/>). The frame must not have been released.</summary>
    private static Guid OutputSession(MuxOutboundFrame frame) =>
        new(frame.Bytes.Slice(MuxProtocol.FrameHeaderBytes, MuxFrames.SessionIdBytes));

    /// <summary>Caller holds <see cref="_gate"/>, and has checked the connection is open.</summary>
    private void EnqueueLocked(MuxOutboundFrame frame)
    {
        frame.AddRef();
        _queue.Enqueue(frame);
        _enqueuedFrames++;
        Account(frame, frame.Length);
        Monitor.Pulse(_gate);
    }

    /// <summary>
    /// Caller holds <see cref="_gate"/>. Charges (positive) or refunds (negative) the frame's own account: the one
    /// <see cref="MuxOutboundFrame.IsBulk"/> chose at enqueue, since a frame's kind and mark never change.
    /// </summary>
    private void Account(MuxOutboundFrame frame, long delta)
    {
        if (_resyncFrames.Count > 0 && _resyncFrames.ContainsKey(frame))
        {
            _queuedResyncBytes += delta;
            if (delta < 0) _resyncFrames.Remove(frame); // refunded once: written, or dropped with the queue
        }
        else if (frame.IsBulk) _queuedSnapshotBytes += delta;
        else if (ChargedAsOutputLocked(frame)) // _resync is settled before the first Output frame
        {
            _queuedOutputBytes += delta;
            Guid session = OutputSession(frame);
            long left = _queuedOutputBySession.GetValueOrDefault(session) + delta;
            if (left > 0) _queuedOutputBySession[session] = left;
            else _queuedOutputBySession.Remove(session);
        }
        else _queuedBytes += delta;
    }

    /// <summary>
    /// Ends the connection now: drops queued frames and closes the stream, which unblocks both
    /// threads. For <c>client_too_slow</c> the reason cannot be delivered - the peer is not reading -
    /// so it is recorded here and logged (spec §9.5).
    /// </summary>
    public void Abort(string reason)
    {
        MuxOutboundFrame[] dropped;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            Interlocked.CompareExchange(ref _closeReason, reason, null);
            dropped = _queue.ToArray();
            _queue.Clear();
            _caughtUp.Clear(); // nobody is brought back in step on a closed connection; its close-time detach tells the sessions
            foreach (MuxOutboundFrame f in dropped) Account(f, -f.Length);
            Monitor.PulseAll(_gate);
        }

        foreach (MuxOutboundFrame f in dropped) f.Release();
        if (reason == MuxErrorCodes.ClientTooSlow)
        {
            // SafeLog: this runs on a session parse thread (Broadcast -> TryEnqueue -> Abort)
            // outside any try, and must still reach the stream dispose below.
            SafeLog($"[MuxServer] connection {ConnectionId} disconnected: {reason} (send budget of {_server.Options.ClientSendBudgetBytes} stream bytes or {_server.Options.MaxQueuedSnapshotBytes} snapshot bytes exceeded).");
        }

        // Closing is the goal; a transport that complains while being closed is already closed
        // as far as this connection is concerned.
        try { _stream.Dispose(); }
        catch (IOException) { /* the peer end is already gone */ }
        catch (ObjectDisposedException) { /* disposed by the other thread first */ }
    }

    /// <summary>Sends one last frame (the peer is still reading and deserves the reason), then closes.</summary>
    private void CloseAfter(MuxOutboundFrame finalFrame, string reason)
    {
        MuxOutboundFrame[] dropped;
        lock (_gate)
        {
            if (_closed || _closeAfterFlush)
            {
                finalFrame.Release();
                return;
            }

            Interlocked.CompareExchange(ref _closeReason, reason, null);
            dropped = _queue.ToArray();
            _queue.Clear();
            _caughtUp.Clear();
            foreach (MuxOutboundFrame f in dropped) Account(f, -f.Length);
            _queue.Enqueue(finalFrame); // takes over the caller's reference
            _enqueuedFrames++;
            Account(finalFrame, finalFrame.Length);
            _closeAfterFlush = true;
            Monitor.PulseAll(_gate);
        }

        foreach (MuxOutboundFrame f in dropped) f.Release();
    }

    /// <summary>
    /// Never throws: building the response frame is itself untrusted-input-adjacent (the message
    /// usually echoes something the peer sent), so a failure here - most plausibly
    /// <see cref="MuxErrorCodes.FrameTooLarge"/> from an oversize message - falls back to a plain
    /// abort instead of escaping from inside a reader-thread catch clause and killing the process.
    /// </summary>
    private void CloseWithError(long requestId, string code, string message)
    {
        MuxOutboundFrame frame;
        try
        {
            frame = MuxFrames.Response(new MuxResponse { Id = requestId, Error = new MuxError { Code = code, Message = message } });
        }
        catch (Exception ex)
        {
            SafeLog($"[MuxServer] connection {ConnectionId}: could not build a close-with-error frame for '{code}': {ex.Message}");
            Abort(code);
            return;
        }

        CloseAfter(frame, code);
    }

    /// <summary>At most 64 characters of client-supplied text, so an oversize field never blows up an echo of it.</summary>
    private static string Clip(string value) =>
        value.Length <= 64 ? value : string.Concat(value.AsSpan(0, 64), "…");

    private void SafeLog(string message)
    {
        // Called from catch clauses and parse threads: a throwing host logger must never turn a
        // report about a failure into a second, escaping failure.
        try { _server.Log(message); }
        catch (Exception) { /* deliberately swallowed - see above */ }
    }

    private void SendLoop()
    {
        try
        {
            try
            {
                while (TryTakeNext(out MuxOutboundFrame? frame))
                {
                    int length = frame.Length;
                    try
                    {
                        WriteFrame(frame);
                    }
                    finally
                    {
                        lock (_gate) Account(frame, -length); // Kind and IsBulk stay readable after Release
                        frame.Release();
                    }

                    // Reached only when the write succeeded. Frames are not pooled (only their
                    // buffers are), so reference identity cannot match a later frame.
                    if (ReferenceEquals(frame, Volatile.Read(ref _shutdownReply))) RaiseShutdownRequested();
                    NoteWritten();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
            {
                // The peer went away or the stream was closed under us (Abort from another
                // thread): not an error, just the end of this connection. The Abort below closes
                // up with whatever reason was recorded first.
            }

            Abort(CloseReason ?? ReasonDisconnected);
        }
        catch (Exception ex)
        {
            // Last resort: nothing may escape a background thread's entry point and crash the
            // process over one client's connection (spec §9: untrusted input is a per-connection
            // failure, never a server-wide one).
            SafeLog($"[MuxServer] connection {ConnectionId} sender loop crashed: {ex}");
            try { Abort(MuxErrorCodes.Internal); }
            catch (Exception) { /* already logged; nothing may escape this thread's entry point */ }
        }
        finally
        {
            NotifyThreadFinished();
        }
    }

    /// <summary>
    /// Sender thread: writes the frame, a slice at a time, stamping <see cref="_lastProgressTicks"/> whenever the
    /// transport has taken one. Most frames are one slice; a snapshot of tens of MiB on a slow link is many, and each
    /// shows the link is alive (<see cref="AbortIfLagStalled"/>).
    /// </summary>
    private void WriteFrame(MuxOutboundFrame frame)
    {
        ReadOnlySpan<byte> bytes = frame.Bytes;
        do
        {
            int count = Math.Min(bytes.Length, WriteSliceBytes);
            _stream.Write(bytes[..count]);
            bytes = bytes[count..];
            Volatile.Write(ref _lastProgressTicks, Environment.TickCount64);
        }
        while (!bytes.IsEmpty);
    }

    /// <summary>
    /// Sender thread, after a frame was written in full: tells every lagging session whose wait is over
    /// (<see cref="_caughtUp"/>). Outside the gate: the observer posts to its session's control queue.
    /// </summary>
    private void NoteWritten()
    {
        List<(long After, IMuxLagObserver Observer, long Token)>? due = null;
        lock (_gate)
        {
            _writtenFrames++;
            while (_caughtUp.Count > 0 && _caughtUp.Peek().After <= _writtenFrames) (due ??= new()).Add(_caughtUp.Dequeue());
        }

        if (due is null) return;
        foreach ((_, IMuxLagObserver observer, long token) in due)
        {
            try { observer.OnCaughtUp(this, token); }
            catch (Exception ex) { SafeLog($"[MuxServer] connection {ConnectionId}: asking for a resync failed: {ex.Message}"); }
        }
    }

    private bool TryTakeNext([NotNullWhen(true)] out MuxOutboundFrame? frame)
    {
        lock (_gate)
        {
            while (_queue.Count == 0)
            {
                if (_closed || _closeAfterFlush)
                {
                    frame = null;
                    return false;
                }

                Monitor.Wait(_gate);
            }

            frame = _queue.Dequeue();
            return true;
        }
    }

    private void ReadLoop()
    {
        try
        {
            try
            {
                while (!IsClosing)
                {
                    MuxInboundFrame? frame = MuxFrameReader.Read(_stream, _server.Options.MaxInboundFrameBytes);
                    if (frame is null) break;
                    using (frame)
                    {
                        Dispatch(frame);
                    }
                }
            }
            catch (MuxProtocolException ex)
            {
                CloseWithError(0, ex.Code, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The peer closed or the stream was aborted from another thread: the connection is
                // over, and the finally below does the cleanup either way.
            }
            catch (Exception ex)
            {
                SafeLog($"[MuxServer] connection {ConnectionId} reader failed: {ex}");
                CloseWithError(0, MuxErrorCodes.Internal, ex.Message);
            }
            finally
            {
                foreach (Guid id in _attached)
                {
                    if (_server.TryGetSession(id, out HeadlessTerminalSession? session)) session.PostDetach(this);
                }

                _attached.Clear();
                foreach (Guid id in _recordingSessions) _ = ReleaseRecordingObservationAsync(id);
                _recordingSessions.Clear();
                foreach (Guid id in _flightSessions) _ = ReleaseFlightOwnershipAsync(id);
                _flightSessions.Clear();
                if (!IsClosing) Abort(ReasonDisconnected);
            }
        }
        catch (Exception ex)
        {
            // Last resort: nothing may escape a background thread's entry point and crash the
            // process over one client's connection (spec §9: untrusted input is a per-connection
            // failure, never a server-wide one).
            SafeLog($"[MuxServer] connection {ConnectionId} reader loop crashed: {ex}");
            try { Abort(MuxErrorCodes.Internal); }
            catch (Exception) { /* already logged; nothing may escape this thread's entry point */ }
        }
        finally
        {
            NotifyThreadFinished();
        }
    }

    /// <summary>
    /// The last of the reader and the sender to finish tells the server: see the remarks on
    /// <see cref="_activeThreads"/>.
    /// </summary>
    private void NotifyThreadFinished()
    {
        if (Interlocked.Decrement(ref _activeThreads) == 0)
        {
            _server.OnConnectionClosed(this);
        }
    }

    private void Dispatch(MuxInboundFrame frame)
    {
        if (ProtocolVersion == 0)
        {
            if (frame.Kind != MuxFrameKind.Request)
            {
                throw new MuxProtocolException(MuxErrorCodes.ProtocolError, "The first frame must be a hello request.");
            }

            MuxRequest hello = MuxFrames.ParseJson(frame.Payload, MuxJsonContext.Default.MuxRequest);
            if (hello.Method != MuxMethods.Hello)
            {
                throw new MuxProtocolException(MuxErrorCodes.ProtocolError, $"Expected hello, got '{Clip(hello.Method)}'.");
            }

            HandleHello(hello);
            return;
        }

        switch (frame.Kind)
        {
            case MuxFrameKind.Request:
                HandleRequest(MuxFrames.ParseJson(frame.Payload, MuxJsonContext.Default.MuxRequest));
                break;
            case MuxFrameKind.Input:
            case MuxFrameKind.KeyboardText:
                if (!MuxFrames.TryParseInput(frame.Payload, out Guid id, out ReadOnlySpan<byte> utf8))
                {
                    throw new MuxProtocolException(MuxErrorCodes.ProtocolError, "Input frame shorter than its session id.");
                }

                if (_readOnlySessions.ContainsKey(id))
                {
                    NoteReadOnlyDrop(id, "input");
                    break;
                }

                ForwardInput(id, utf8, frame.Kind == MuxFrameKind.KeyboardText);
                break;
            default:
                throw new MuxProtocolException(MuxErrorCodes.ProtocolError, $"A client may not send {frame.Kind} frames.");
        }
    }

    private void ForwardInput(Guid id, ReadOnlySpan<byte> input, bool keyboardText)
    {
        if (!_server.TryGetSession(id, out HeadlessTerminalSession? session)) return;
        if (_byteInput) session.TrySendInputBytes(input, keyboardText);
        else session.SendInput(Encoding.UTF8.GetString(input), keyboardText);
    }

    private int _maxSixelRasterPolicy;
    private int _maxImagePolicy;

    private void HandleHello(MuxRequest request)
    {
        HelloParams p = MuxFrames.ParseParams(request.Params, MuxJsonContext.Default.HelloParams);
        if (p.MaxSixelRasterPolicy < 0)
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, "Negative SIXEL raster policy ceiling.");
        _maxSixelRasterPolicy = Math.Min(p.MaxSixelRasterPolicy, Ntilde.VT.SixelRasterPolicy.EnabledVersion);
        if (p.MaxImagePolicy < 0)
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, "Negative image policy ceiling.");
        _maxImagePolicy = Math.Min(p.MaxImagePolicy, Ntilde.VT.PersistentImagePolicy.EnabledVersion);
        MuxServerOptions o = _server.Options;
        if (MuxProtocol.NegotiateVersion(o.MinProtocolVersion, o.MaxProtocolVersion, p.MinVersion, p.MaxVersion) is not int chosen)
        {
            CloseWithError(request.Id, MuxErrorCodes.VersionMismatch,
                $"Server speaks {o.MinProtocolVersion}..{o.MaxProtocolVersion}; client offered {p.MinVersion}..{p.MaxVersion}.");
            return;
        }

        Volatile.Write(ref _clientKind, Clip(p.ClientKind ?? string.Empty));

        // Evict before welcome (spec §2.5), and record our own id only afterwards: two twins hello-ing
        // at once then cannot each see the other as live and both die.
        if (p.ClientInstanceId is { } instanceId)
        {
            if (instanceId.Length > MaxClientInstanceIdLength)
            {
                SafeLog($"[MuxServer] connection {ConnectionId}: ignoring a clientInstanceId of {instanceId.Length} characters (limit {MaxClientInstanceIdLength}).");
            }
            else
            {
                _server.EvictTwins(this, instanceId);
                Volatile.Write(ref _clientInstanceId, instanceId);
            }
        }

        _byteInput = p.ByteInput;
        lock (_gate) _resync = p.Resync; // before the version: no attach, and so no Output frame, precedes it
        Volatile.Write(ref _version, chosen);
        bool loginSessionEnded = LoginSessionEnded(o);
        Reply(request, new WelcomeResult
        {
            Version = chosen,
            MaxSixelRasterPolicy = _maxSixelRasterPolicy,
            MaxImagePolicy = _maxImagePolicy,
            ForceConPtyFiltering = o.ForceConPtyFiltering,
            ServerVersion = string.IsNullOrEmpty(o.AppVersion) ? null : o.AppVersion,
            LoginSessionEnded = loginSessionEnded ? true : null,
            SupportsPresentationOnly = true,
            SupportsByteInput = _byteInput,
            SupportsKeyboardText = true,
            HistoryLimits = new MuxHistoryLimits { MaxRows = o.MaxSessionHistoryRows, MaxBytes = o.MaxSessionScrollbackBytes, MaxAttachRows = o.MaxAttachScrollbackRows },
        }, MuxJsonContext.Default.WelcomeResult);
    }

    private static int s_loginSessionEndedLogged;

    /// <summary>The options' login probe; a probe that throws reports nothing (logged).</summary>
    private bool LoginSessionEnded(MuxServerOptions o)
    {
        if (o.LoginSessionEnded is not { } probe) return false;
        try
        {
            if (!probe()) return false;
            // Once per process: every hello asks again, and an agent's tools may connect often.
            if (Interlocked.Exchange(ref s_loginSessionEndedLogged, 1) == 0)
                SafeLog("[MuxServer] this daemon has outlived its login session: the shells it starts cannot look up the user. Reported in every welcome from now on.");
            return true;
        }
        catch (Exception ex)
        {
            SafeLog($"[MuxServer] connection {ConnectionId}: the login session probe failed: {ex.Message}");
            return false;
        }
    }

    private void HandleRequest(MuxRequest request)
    {
        try
        {
            switch (request.Method)
            {
                case MuxMethods.Ping:
                    ReplyEmpty(request);
                    break;
                case MuxMethods.Shutdown:
                    HandleShutdown(request);
                    break;
                case MuxMethods.ListSessions:
                    Reply(request, new ListSessionsResult { Sessions = _server.ListSessions() }, MuxJsonContext.Default.ListSessionsResult);
                    break;
                case MuxMethods.Spawn:
                    SpawnParams spawn = Params(request, MuxJsonContext.Default.SpawnParams);
                    SixelPolicyAdmission.Require(spawn.RequiredSixelRasterPolicy, _maxSixelRasterPolicy);
                    ImagePolicyAdmission.Policy.Require(spawn.RequiredImagePolicy, _maxImagePolicy);
                    Guid spawned = _server.Spawn(spawn);
                    Reply(request, new SpawnResult
                    {
                        SessionId = spawned,
                        RequiredSixelRasterPolicy = spawn.RequiredSixelRasterPolicy,
                        RequiredImagePolicy = spawn.RequiredImagePolicy,
                    }, MuxJsonContext.Default.SpawnResult);
                    break;
                case MuxMethods.Attach:
                    HandleAttach(request);
                    break;
                case MuxMethods.Detach:
                    {
                        DetachParams p = Params(request, MuxJsonContext.Default.DetachParams);

                        // Whether a detach naming an older attach is stale is decided on the parse
                        // thread, the only place that knows which attaches took effect. Only a plain
                        // detach is sure to end the subscription, so only it drops the cleanup entry.
                        if (_attached.Contains(p.SessionId) && _server.TryGetSession(p.SessionId, out HeadlessTerminalSession? s))
                        {
                            s.PostDetach(this, p.UserDetached == true, p.AttachRequestId);
                        }

                        if (p.AttachRequestId is null) _attached.Remove(p.SessionId);
                        ReplyEmpty(request);
                        break;
                    }

                case MuxMethods.Kill:
                    {
                        SessionIdParams p = Params(request, MuxJsonContext.Default.SessionIdParams);
                        _attached.Remove(p.SessionId);
                        _server.Kill(p.SessionId, this, ClientKind);
                        ReplyEmpty(request);
                        break;
                    }

                case MuxMethods.Resize:
                    {
                        ResizeParams p = Params(request, MuxJsonContext.Default.ResizeParams);
                        if (_readOnlySessions.ContainsKey(p.SessionId))
                        {
                            NoteReadOnlyDrop(p.SessionId, "resize");
                            ReplyEmpty(request);
                            break;
                        }

                        _server.RequireGeometry(p.Cols, p.Rows);
                        if (p.Presentation is { } presentation)
                        {
                            _server.RequireGeometry(presentation.Cols, presentation.Rows);
                            MuxServer.RequireHistoryRequest(presentation.MaxHistory);
                        }
                        Session(p.SessionId).PostResize(this, p.Cols, p.Rows, p.Presentation, p.PresentationOnly); // named: its kitty flag is this client's own
                        ReplyEmpty(request);
                        break;
                    }

                case MuxMethods.SessionInfo:
                    {
                        HeadlessTerminalSession s = Session(Params(request, MuxJsonContext.Default.SessionIdParams).SessionId);
                        Reply(request, new SessionInfoResult
                        {
                            Running = !s.IsExited,
                            ExitCode = s.ExitCode,
                            HasActiveChildProcesses = !s.IsExited && s.Inner.HasActiveChildProcesses,
                            Pid = (s.Inner as RustPtySession)?.Pid,
                            Title = s.Title,
                            Cwd = s.Cwd,
                            AttachedClients = s.AttachedClients,
                            InteractiveClients = ProtocolVersion >= MuxProtocol.SessionEventsVersion ? s.InteractiveClients : null, // v2 only: a v1 peer sees the v1 shape
                        }, MuxJsonContext.Default.SessionInfoResult);
                        break;
                    }

                case MuxMethods.StartRecording:
                    {
                        StartRecordingParams p = Params(request, MuxJsonContext.Default.StartRecordingParams);
                        var recordingSession = LiveSession(p.SessionId);
                        _recordingSessions.Add(p.SessionId);
                        _ = CompleteRecordingStartAsync(request, recordingSession.StartRecordingAsync(p.Path, this));
                        break;
                    }
                case MuxMethods.StopRecording:
                    _ = CompleteRecordingRequestAsync(request, Session(Params(request, MuxJsonContext.Default.SessionIdParams).SessionId).StopRecordingAsync());
                    break;
                case MuxMethods.EnableFlightRecording:
                    {
                        EnableFlightRecordingParams p = Params(request, MuxJsonContext.Default.EnableFlightRecordingParams);
                        if (p.MaxBytes <= 0) throw new MuxRequestException(MuxErrorCodes.ProtocolError, "maxBytes must be positive.");
                        var session = LiveSession(p.SessionId);
                        _flightSessions.Add(p.SessionId);
                        _ = CompleteRecordingRequestAsync(request, session.EnableFlightRecordingAsync(ConnectionId, Math.Min(p.MaxBytes, _server.Options.MaxFlightRecordingBytes)));
                        break;
                    }
                case MuxMethods.DisableFlightRecording:
                    {
                        var id = Params(request, MuxJsonContext.Default.SessionIdParams).SessionId;
                        var session = Session(id);
                        _flightSessions.Remove(id);
                        _ = CompleteRecordingRequestAsync(request, session.DisableFlightRecordingAsync(ConnectionId));
                        break;
                    }
                case MuxMethods.ExportFlight:
                    _ = CompleteFlightExportAsync(request, Session(Params(request, MuxJsonContext.Default.SessionIdParams).SessionId).ExportFlightAsync());
                    break;
                case MuxMethods.ReadScreen:
                    HandleReadScreen(request);
                    break;
                case MuxMethods.Hello:
                    throw new MuxProtocolException(MuxErrorCodes.ProtocolError, "hello may only be sent once.");
                default:
                    ReplyError(request, MuxErrorCodes.ProtocolError, $"Unknown method '{Clip(request.Method)}'.");
                    break;
            }
        }
        catch (MuxRequestException ex)
        {
            ReplyError(request, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is not MuxProtocolException)
        {
            // A well-formed request whose *operation* failed - most plausibly the session's own
            // StartRecording on an unwritable path, or a flight export hitting I/O. That is this
            // request's failure, never the connection's: letting it reach ReadLoop's generic catch
            // would close the shared connection and disconnect every other pane on the client.
            // (A MuxProtocolException still propagates: malformed input does end the connection.)
            SafeLog($"[MuxServer] connection {ConnectionId}: {Clip(request.Method)} failed: {ex}");
            string message = ex.Message.Length <= 512 ? ex.Message : string.Concat(ex.Message.AsSpan(0, 512), "…");
            ReplyError(request, MuxErrorCodes.Internal, $"{ex.GetType().Name}: {message}");
        }
    }

    private async Task CompleteRecordingStartAsync(MuxRequest request, Task<StartRecordingResult> operation)
    {
        await Task.Yield();
        try { Reply(request, await operation.ConfigureAwait(false), MuxJsonContext.Default.StartRecordingResult); }
        catch (Exception ex) { ReplyRecordingFailure(request, ex); }
    }

    private async Task CompleteRecordingRequestAsync(MuxRequest request, Task operation)
    {
        await Task.Yield(); // even an already-completed operation must not do completion work on the reader
        try { await operation.ConfigureAwait(false); ReplyEmpty(request); }
        catch (Exception ex) { ReplyRecordingFailure(request, ex); }
    }

    private async Task CompleteFlightExportAsync(MuxRequest request, Task<ExportFlightResult> operation)
    {
        await Task.Yield();
        try { Reply(request, await operation.ConfigureAwait(false), MuxJsonContext.Default.ExportFlightResult); }
        catch (Exception ex) { ReplyRecordingFailure(request, ex); }
    }

    private void ReplyRecordingFailure(MuxRequest request, Exception ex)
    {
        SafeLog($"[MuxServer] connection {ConnectionId}: {Clip(request.Method)} failed: {ex}");
        string code = ex is RecordingException recording ? recording.Failure.Kind switch
        {
            RecordingFailureKind.Open => MuxErrorCodes.RecordingOpenFailed,
            RecordingFailureKind.Overflow => MuxErrorCodes.RecordingOverflow,
            RecordingFailureKind.FlushTimeout => MuxErrorCodes.RecordingFlushTimeout,
            _ => MuxErrorCodes.RecordingWriteFailed
        } : MuxErrorCodes.Internal;
        ReplyError(request, code, $"{ex.GetType().Name}: {Clip(ex.Message)}");
    }

    private async Task ReleaseRecordingObservationAsync(Guid sessionId)
    {
        await Task.Yield(); // Cleanup cannot hold the connection reader behind the parser queue.
        try
        {
            if (_server.TryGetSession(sessionId, out HeadlessTerminalSession? session))
                await session.RemoveRecordingObserverAsync(this).ConfigureAwait(false);
        }
        catch (Exception ex) { SafeLog($"[MuxServer] recording observer cleanup failed: {ex.Message}"); }
    }

    private async Task ReleaseFlightOwnershipAsync(Guid sessionId)
    {
        await Task.Yield(); // a full data queue must not hold connection teardown up
        try
        {
            if (_server.TryGetSession(sessionId, out HeadlessTerminalSession? session))
                await session.DisableFlightRecordingAsync(ConnectionId).ConfigureAwait(false);
        }
        catch (Exception ex) { SafeLog($"[MuxServer] flight ownership cleanup failed: {ex.Message}"); }
    }

    private void HandleAttach(MuxRequest request)
    {
        if (request.Id == 0)
        {
            throw new MuxProtocolException(MuxErrorCodes.ProtocolError, "attach needs a request id: its reply is the snapshot.");
        }

        AttachParams p = Params(request, MuxJsonContext.Default.AttachParams);
        if (!MuxAttachModes.TryParse(p.Mode, out MuxAttachMode mode))
        {
            throw new MuxRequestException(MuxErrorCodes.ProtocolError, $"Unknown attach mode '{Clip(p.Mode ?? string.Empty)}'.");
        }

        HeadlessTerminalSession session = Session(p.SessionId);
        SixelPolicyAdmission.RequireSession(session.RequiredSixelRasterPolicy, p.RequiredSixelRasterPolicy, _maxSixelRasterPolicy);
        ImagePolicyAdmission.Policy.RequireSession(session.RequiredImagePolicy, p.RequiredImagePolicy, _maxImagePolicy);
        _server.RequireGeometry(p.Presentation.Cols, p.Presentation.Rows);
        MuxServer.RequireHistoryRequest(p.Presentation.MaxHistory);
        int rows = Math.Clamp(p.MaxScrollbackRows, 0, _server.Options.MaxAttachScrollbackRows);
        _attached.Add(p.SessionId);

        // The reply - the Snapshot frame, or an error - comes from the parse thread, which also reports
        // the resulting subscription (OnSubscriptionState). Read-only enforcement follows that report,
        // never this request: a refused or failed attach leaves the connection as it was. Not a
        // security boundary: any same-user process can open another, interactive connection.
        session.PostAttach(this, request.Id, rows, p.Presentation, _server.Options.MaxSnapshotBytes, mode);
    }

    /// <summary>
    /// Phase 5: a session's screen and status for a connection that need not be attached to it. Only the parse thread
    /// may capture, so the reply comes from there, as an attach's does, and subscribes nothing. The row count is
    /// clamped, never refused: <c>protocol_error</c> must keep meaning "this daemon does not know readScreen".
    /// </summary>
    private void HandleReadScreen(MuxRequest request)
    {
        ReadScreenParams p = Params(request, MuxJsonContext.Default.ReadScreenParams);
        HeadlessTerminalSession session = Session(p.SessionId);
        SixelPolicyAdmission.RequireSession(session.RequiredSixelRasterPolicy, p.RequiredSixelRasterPolicy, _maxSixelRasterPolicy);
        if (request.Id == 0) return; // a read does nothing but answer

        int rows = Math.Clamp(p.MaxScrollbackRows, 0, MuxReadScreenLimits.MaxScrollbackRows);

        // Probed here, as sessionInfo does: the probe can walk the process table, and the parse thread is the output path.
        bool hasChildren = !session.IsExited && session.Inner.HasActiveChildProcesses;
        session.PostReadScreen(this, request.Id, rows, _server.Options.MaxReadScreenBytes, hasChildren);
    }

    /// <summary>Reader thread. Once per (session, kind) per connection lifetime, so a client typing into a read-only view does not flood the log.</summary>
    private void NoteReadOnlyDrop(Guid sessionId, string what)
    {
        if (_readOnlyDropLogged.Add((sessionId, what)))
        {
            SafeLog($"[MuxServer] connection {ConnectionId} ({ClientKind}) is read-only on session {sessionId}: dropping its {what} (logged once)");
        }
    }

    private static T Params<T>(MuxRequest request, JsonTypeInfo<T> typeInfo) where T : class =>
        MuxFrames.ParseParams(request.Params, typeInfo); // malformed → MuxProtocolException → connection closed

    private HeadlessTerminalSession Session(Guid id) =>
        _server.TryGetSession(id, out HeadlessTerminalSession? s) ? s : throw new MuxRequestException(MuxErrorCodes.UnknownSession, $"No session {id}.");

    private HeadlessTerminalSession LiveSession(Guid id)
    {
        HeadlessTerminalSession s = Session(id);
        return s.IsExited ? throw new MuxRequestException(MuxErrorCodes.SessionExited, $"Session {id} has exited.") : s;
    }

    private void Reply<T>(MuxRequest request, T result, JsonTypeInfo<T> typeInfo)
    {
        if (request.Id == 0) return;
        MuxOutboundFrame frame;
        try
        {
            frame = MuxFrames.Response(new MuxResponse { Id = request.Id, Result = MuxFrames.ToElement(result, typeInfo) });
        }
        catch (MuxProtocolException ex) when (ex.Code == MuxErrorCodes.FrameTooLarge)
        {
            ReplyError(request, ex.Code, ex.Message);
            return;
        }

        Send(frame);
    }

    /// <summary>
    /// Replies, and has the sender raise <see cref="MuxServer.ShutdownRequested"/> once that reply
    /// is written (see <see cref="_shutdownReply"/>). A request that wants no reply raises it now.
    /// If the reply never reaches the wire (the peer went away first), the event is not raised:
    /// the client saw a failure and may retry.
    /// </summary>
    private void HandleShutdown(MuxRequest request)
    {
        if (request.Id == 0)
        {
            RaiseShutdownRequested();
            return;
        }

        MuxOutboundFrame frame = MuxFrames.Response(new MuxResponse { Id = request.Id, Result = MuxFrames.ToElement(new MuxEmpty(), MuxJsonContext.Default.MuxEmpty) });
        Volatile.Write(ref _shutdownReply, frame); // before it is queued, so the sender cannot miss it
        Send(frame);
    }

    /// <summary>
    /// Off this connection's threads: the handler tears the server down, and Dispose -> Abort must
    /// not run on the very thread it is stopping. Control plane, not the output path.
    /// </summary>
    private void RaiseShutdownRequested() =>
        ThreadPool.UnsafeQueueUserWorkItem(static s => s.RequestShutdown(), _server, preferLocal: false);

    private void ReplyEmpty(MuxRequest request) => Reply(request, new MuxEmpty(), MuxJsonContext.Default.MuxEmpty);

    private void ReplyError(MuxRequest request, string code, string message)
    {
        if (request.Id == 0)
        {
            SafeLog($"[MuxServer] {Clip(request.Method)} (no reply wanted) failed: {code}: {message}");
            return;
        }

        MuxOutboundFrame frame;
        try
        {
            frame = MuxFrames.Response(new MuxResponse { Id = request.Id, Error = new MuxError { Code = code, Message = message } });
        }
        catch (Exception ex)
        {
            SafeLog($"[MuxServer] connection {ConnectionId}: could not build an error reply for '{code}': {ex.Message}");
            Abort(MuxErrorCodes.Internal);
            return;
        }

        Send(frame);
    }

    private void Send(MuxOutboundFrame frame)
    {
        try { TryEnqueue(frame); }
        finally { frame.Release(); }
    }
}
