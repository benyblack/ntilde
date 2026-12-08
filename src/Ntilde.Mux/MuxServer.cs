using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Ntilde.Mux.Contracts;
using Ntilde.Mux.Transport;
using Ntilde.Pty;

namespace Ntilde.Mux;

/// <summary>
/// Hosts headless sessions and serves them to clients over any <see cref="Stream"/>. Phase 2 runs
/// this inside <c>ntilde mux serve</c> with a pipe/socket <see cref="IMuxListener"/>.
/// </summary>
public sealed class MuxServer : IDisposable
{
    /// <summary>
    /// Set in every spawned shell to its own session id ("D" format), so <c>ntilde mux attach</c>
    /// run inside a session can refuse to attach to that same session (tmux's <c>$TMUX</c> check).
    /// </summary>
    public const string SessionEnvironmentVariable = "NTILDE_MUX_SESSION";

    private readonly ITerminalSessionFactory _factory;
    private readonly ConcurrentDictionary<Guid, HeadlessTerminalSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, MuxServerConnection> _connections = new();
    private readonly CancellationTokenSource _cts = new();
    private IMuxListener? _listener;
    private Thread? _acceptThread;
    private int _disposed;

    // Serializes connection registration against TryBeginIdleShutdown (spec §4): a connection either
    // registers before the idle check (which then refuses) or is refused after it.
    private readonly object _lifecycleGate = new();
    private bool _acceptingStopped;

    public MuxServer(ITerminalSessionFactory sessionFactory, MuxServerOptions? options = null)
    {
        _factory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        Options = Validate(options ?? new MuxServerOptions());
    }

    /// <summary>
    /// Refuses values that cannot work instead of failing later on a worker thread - e.g. a
    /// <see cref="MuxServerOptions.MaxSnapshotBytes"/> no frame can carry, which would make every
    /// large attach go unanswered until the client's request timeout.
    /// </summary>
    private static MuxServerOptions Validate(MuxServerOptions options)
    {
        MuxServerOptions o = options;
        if (o.ClientSendBudgetBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), o.ClientSendBudgetBytes, "ClientSendBudgetBytes must be positive.");
        if (o.MaxQueuedSnapshotBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxQueuedSnapshotBytes, "MaxQueuedSnapshotBytes must be positive.");
        if (o.MaxSnapshotBytes <= 0 || o.MaxSnapshotBytes > MuxProtocol.MaxFrameBytes - MuxFrames.SnapshotHeaderBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), o.MaxSnapshotBytes,
                $"MaxSnapshotBytes must be in 1..{MuxProtocol.MaxFrameBytes - MuxFrames.SnapshotHeaderBytes} (one frame minus the snapshot header).");
        }

        if (o.MaxInboundFrameBytes <= 0 || o.MaxInboundFrameBytes > MuxProtocol.MaxFrameBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), o.MaxInboundFrameBytes, $"MaxInboundFrameBytes must be in 1..{MuxProtocol.MaxFrameBytes}.");
        }

        if (o.MaxReadScreenBytes <= 0 || o.MaxReadScreenBytes > MuxReadScreenLimits.MaxSnapshotBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), o.MaxReadScreenBytes,
                $"MaxReadScreenBytes must be in 1..{MuxReadScreenLimits.MaxSnapshotBytes} (the protocol's readScreen cap).");
        }

        if (o.MaxAttachScrollbackRows < 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxAttachScrollbackRows, "MaxAttachScrollbackRows cannot be negative.");
        if (o.MaxSessionHistoryRows < 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxSessionHistoryRows, "MaxSessionHistoryRows cannot be negative.");
        if (o.MaxSessionScrollbackBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxSessionScrollbackBytes, "MaxSessionScrollbackBytes must be positive.");
        if (o.MaxCells <= 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxCells, "MaxCells must be positive.");
        if (o.MaxDimension <= 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxDimension, "MaxDimension must be positive.");
        if (o.MaxFlightRecordingBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxFlightRecordingBytes, "MaxFlightRecordingBytes must be positive.");
        if (o.MaxQueuedInputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), o.MaxQueuedInputBytes, "MaxQueuedInputBytes must be positive.");
        if (o.SessionChangedInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), o.SessionChangedInterval, "SessionChangedInterval cannot be negative.");
        if (o.AcceptRetryInitialDelay <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), o.AcceptRetryInitialDelay, "AcceptRetryInitialDelay must be positive.");
        if (o.AcceptRetryMaxDelay < o.AcceptRetryInitialDelay) throw new ArgumentOutOfRangeException(nameof(options), o.AcceptRetryMaxDelay, "AcceptRetryMaxDelay cannot be shorter than AcceptRetryInitialDelay.");
        if (o.AcceptFailureLogInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), o.AcceptFailureLogInterval, "AcceptFailureLogInterval cannot be negative.");
        return o;
    }

    public MuxServerOptions Options { get; }
    public int ConnectionCount => _connections.Count;

    /// <summary>Tests: the live connections.</summary>
    internal IReadOnlyCollection<MuxServerConnection> ConnectionsForTest => _connections.Values.ToArray();
    /// <summary>A snapshot of the ids of the sessions this server hosts right now (a copy, hence a method).</summary>
    public IReadOnlyCollection<Guid> GetSessionIds() => _sessions.Keys.ToArray();

    internal event Action<MuxServerConnection>? ConnectionClosed;

    /// <summary>
    /// A client sent <c>shutdown</c>. Raised on a thread-pool thread after the reply is queued; the
    /// host is expected to kill every session and dispose the server. Handler exceptions are logged.
    /// </summary>
    public event Action? ShutdownRequested;
    internal event Action? RestartSessionsChanged;

    private long _acceptFailingSinceMs; // Environment.TickCount64 of the current failure streak's first failure; 0 = accepting fine

    /// <summary>
    /// How long accepting has been failing without a single success in between; null while it works.
    /// The accept loop itself never gives up (see <c>AcceptLoop</c>); the host reads this to decide
    /// when a daemon nobody can reach should exit.
    /// </summary>
    public TimeSpan? AcceptFailingFor
    {
        get
        {
            long since = Interlocked.Read(ref _acceptFailingSinceMs);
            return since == 0 ? null : TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - since));
        }
    }

    /// <summary>True once <see cref="TryBeginIdleShutdown"/> succeeded: new connections are refused.</summary>
    public bool IsAcceptingStopped { get { lock (_lifecycleGate) return _acceptingStopped; } }

    /// <summary>Sessions whose child has not exited (a snapshot).</summary>
    public int RunningSessionCount => _sessions.Values.Count(s => !s.IsExited);

    /// <summary>Starts accepting on a dedicated thread. The server owns the listener from here on.</summary>
    public void Start(IMuxListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        if (Interlocked.CompareExchange(ref _listener, listener, null) is not null)
        {
            throw new InvalidOperationException("The server is already started.");
        }

        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "MuxAccept" };
        _acceptThread.Start();
    }

    public void AcceptConnection(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        MuxServerConnection connection;
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _acceptingStopped)
            {
                stream.Dispose();
                return;
            }

            connection = new MuxServerConnection(this, stream);
            _connections[connection.ConnectionId] = connection;
        }

        connection.Start();
    }

    /// <summary>
    /// Removes and disposes exited sessions nobody is attached to that exited at least
    /// <paramref name="grace"/> ago (spec §4). Returns how many were reaped.
    /// </summary>
    public int ReapExitedSessions(TimeSpan grace)
    {
        long now = Environment.TickCount64;
        long graceMs = (long)grace.TotalMilliseconds;
        int reaped = 0;
        foreach (HeadlessTerminalSession s in _sessions.Values)
        {
            if (!s.IsExited || s.AttachedClients != 0 || now - s.ExitedAtMs < graceMs) continue;

            // Remove only this exact instance: never a session that replaced it under the same id.
            if (_sessions.TryRemove(new KeyValuePair<Guid, HeadlessTerminalSession>(s.Id, s)))
            {
                s.Dispose();
                reaped++;
            }
        }

        return reaped;
    }

    /// <summary>
    /// Stops accepting iff there is nothing to serve (no connection, no running session),
    /// atomically with <see cref="AcceptConnection"/>: a connection either registered before (and
    /// this returns false) or is refused after. Idempotent once it has succeeded.
    /// </summary>
    public bool TryBeginIdleShutdown()
    {
        lock (_lifecycleGate)
        {
            if (_acceptingStopped) return true;
            if (!_connections.IsEmpty || RunningSessionCount != 0) return false;
            _acceptingStopped = true;
        }

        _listener?.Dispose();
        return true;
    }

    /// <summary>
    /// Stops accepting and ends every client's connection (the <c>shutdown</c> path, before <see
    /// cref="KillAllSessions"/>). A client that is still connected when its shell is killed hears the shell exit with
    /// code 0, which a window takes for the user's own <c>exit</c> and closes the pane (and with the last tab, itself);
    /// with its connection gone first, the daemon simply goes away, as when it is killed. The shutdown request's own
    /// reply is not lost: the request is raised only once that reply is written.
    /// </summary>
    public void CloseAllConnections(string reason)
    {
        // Accepting stops first, under the gate as in TryBeginIdleShutdown: a connection either registered before (and is
        // closed below) or is refused after - never one that attaches while the sessions are killed and hears their exits.
        lock (_lifecycleGate) _acceptingStopped = true;
        _listener?.Dispose();
        foreach (MuxServerConnection connection in _connections.Values) connection.Abort(reason);
    }

    /// <summary>Kills and disposes every session (the <c>shutdown</c> path).</summary>
    public void KillAllSessions()
    {
        foreach (Guid id in _sessions.Keys)
        {
            if (_sessions.TryRemove(id, out HeadlessTerminalSession? s))
            {
                try { s.Kill(); }
                catch (Exception ex) { Log($"[MuxServer] kill {id} failed: {ex.Message}"); }
                s.Dispose();
            }
        }
    }

    internal void RequestShutdown()
    {
        try { ShutdownRequested?.Invoke(); }
        catch (Exception ex) { Log($"[MuxServer] ShutdownRequested handler threw: {ex}"); }
    }

    internal bool TryGetSession(Guid id, [NotNullWhen(true)] out HeadlessTerminalSession? session) =>
        _sessions.TryGetValue(id, out session);

    /// <summary>
    /// Every peer-supplied geometry (spawn, attach presentation, resize) passes here before it can
    /// reach a <c>TerminalBuffer</c>, which allocates eagerly: over the ceiling is a request error,
    /// never an OOM on a parse thread nor a ResizeEvent that makes every attached client drop.
    /// </summary>
    internal void RequireGeometry(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0)
        {
            throw new MuxRequestException(MuxErrorCodes.ProtocolError, $"Invalid geometry {cols}x{rows}: cols and rows must be positive.");
        }

        if (cols > Options.MaxDimension || rows > Options.MaxDimension || (long)cols * rows > Options.MaxCells)
        {
            throw new MuxRequestException(MuxErrorCodes.ProtocolError,
                $"Geometry {cols}x{rows} exceeds this server's ceiling ({Options.MaxDimension} per dimension, {Options.MaxCells} cells).");
        }
    }

    private static void RequireInitialCellMetrics(float? width, float? height, int sixelRasterPolicy)
    {
        if (width.HasValue != height.HasValue ||
            (width is float w && (!float.IsFinite(w) || w <= 0)) ||
            (height is float h && (!float.IsFinite(h) || h <= 0)))
            throw new MuxRequestException(MuxErrorCodes.ProtocolError, "Initial cell metrics must be an absent pair or two finite positive values.");
        if (sixelRasterPolicy != 0 && (width is not >= 1 || height is not >= 1))
            throw new MuxRequestException(MuxErrorCodes.ProtocolError, "Native SIXEL requires explicit cell metrics of at least one pixel.");
    }

    internal static void RequireHistoryRequest(int? rows)
    {
        if (rows < 0) throw new MuxRequestException(MuxErrorCodes.ProtocolError, "MaxHistory cannot be negative.");
    }

    internal Daemon.ProgramResumePolicy? ProgramResumePolicy { get; set; }

    internal Guid Spawn(SpawnParams p, MuxSessionRestoreState restoreState = MuxSessionRestoreState.Live,
        bool detachedByUser = false, Daemon.SavedProgramResume? restoredProgram = null)
    {
        SixelPolicyAdmission.Require(p.RequiredSixelRasterPolicy, Ntilde.VT.SixelRasterPolicy.EnabledVersion);
        ImagePolicyAdmission.Policy.Require(p.RequiredImagePolicy, Ntilde.VT.PersistentImagePolicy.EnabledVersion);
        RequireGeometry(p.Cols, p.Rows);
        RequireInitialCellMetrics(p.CellWidthPx, p.CellHeightPx, p.RequiredSixelRasterPolicy);
        RequireHistoryRequest(p.MaxHistory);

        // Chosen before the spawn so the shell can be told its own id; added to the caller's
        // overrides, which the PTY layers on top of the daemon's environment. The caller may choose
        // it (codex E1): never one in use, and the check comes before a shell is started. Two
        // spawns racing for one id both pass it; the publish below decides between them.
        Guid id = p.SessionId is { } requested ? RequestedSessionId(requested) : Guid.NewGuid();
        if (_sessions.ContainsKey(id)) throw SessionExists(id);

        var environment = p.EnvironmentOverrides is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(p.EnvironmentOverrides);
        environment[SessionEnvironmentVariable] = id.ToString("D");
        Daemon.ProgramResumeTracker? resume = null;
        if (ProgramResumePolicy is { } policy)
        {
            resume = new Daemon.ProgramResumeTracker(policy, restoredProgram: restoredProgram);
            environment[Daemon.ProgramResumeReport.TokenVariable] = resume.Token;
        }

        var request = new TerminalSessionRequest(
            p.Command, p.Arguments, p.StartingDirectory, p.Cols, p.Rows,
            environment, p.SkipPowerShellPostLaunchInit, Ssh: null)
        {
            KittyKeyboardSupportedFlags = p.KittyKeyboardSupportedFlags,
            MaxHistory = p.MaxHistory,
            DefaultBg = p.DefaultBg,
            DefaultFg = p.DefaultFg,
            CursorColor = p.CursorColor,
            SelectionFg = p.SelectionFg,
            SelectionBg = p.SelectionBg,
            AnsiPalette = p.AnsiPalette,
            CellWidthPx = p.CellWidthPx,
            CellHeightPx = p.CellHeightPx,
        };

        ITerminalSession inner;
        try
        {
            inner = _factory.Create(request);
        }
        catch (Exception ex)
        {
            throw new MuxRequestException(MuxErrorCodes.SpawnFailed, ex.Message);
        }

        if (inner is not ITerminalByteOutput)
        {
            inner.Dispose();
            throw new MuxRequestException(MuxErrorCodes.SpawnFailed,
                $"{inner.GetType().Name} does not expose raw output, so it cannot be multiplexed.");
        }

        HeadlessTerminalSession session;
        try
        {
            session = new HeadlessTerminalSession(id, inner, new HeadlessSessionOptions
            {
                Title = restoreState == MuxSessionRestoreState.Live && string.IsNullOrEmpty(p.Title) ? p.Command : p.Title,
                Command = p.Command,
                Arguments = p.Arguments,
                StartingDirectory = p.StartingDirectory,
                RestoreState = restoreState,
                DetachedByUser = detachedByUser,
                ProgramResume = resume,
                Cols = p.Cols,
                Rows = p.Rows,
                KittyKeyboardSupportedFlags = p.KittyKeyboardSupportedFlags,
                DefaultBg = p.DefaultBg,
                DefaultFg = p.DefaultFg,
                CursorColor = p.CursorColor,
                SelectionFg = p.SelectionFg,
                SelectionBg = p.SelectionBg,
                AnsiPalette = p.AnsiPalette,
                CellWidthPx = p.CellWidthPx,
                CellHeightPx = p.CellHeightPx,
                MaxHistory = Math.Min(p.MaxHistory ?? MuxHistoryLimits.DefaultRows, Options.MaxSessionHistoryRows),
                MaxHistoryLimit = Options.MaxSessionHistoryRows,
                MaxScrollbackBytes = Options.MaxSessionScrollbackBytes,
                ForceConPtyFiltering = Options.ForceConPtyFiltering,
                RequiredSixelRasterPolicy = p.RequiredSixelRasterPolicy,
                RequiredImagePolicy = p.RequiredImagePolicy,
                Log = Options.Log,
                MaxQueuedInputBytes = Options.MaxQueuedInputBytes,
                SessionChangedInterval = Options.SessionChangedInterval,
            });
        }
        catch (Exception ex)
        {
            // The factory already started a child: nothing else will ever own it, so end it here
            // rather than leak a process, and report the failure as the spawn's (not an internal
            // error that would close this client's connection).
            try { inner.Dispose(); }
            catch (Exception disposeEx) { Log($"[MuxServer] disposing an unwrapped session failed: {disposeEx.Message}"); }
            throw new MuxRequestException(MuxErrorCodes.SpawnFailed, $"The session could not be multiplexed: {ex.Message}");
        }

        bool stopping;
        bool added;
        lock (_lifecycleGate)
        {
            stopping = _acceptingStopped || Volatile.Read(ref _disposed) != 0;
            added = !stopping && _sessions.TryAdd(id, session);
        }

        if (!added)
        {
            // A competing spawn owns this id, or shutdown has already frozen the session registry.
            session.Dispose();
            if (stopping) throw ServerStopping();
            throw SessionExists(id);
        }

        // Dispose may have run while the factory was spawning (it sets _disposed before it sweeps
        // _sessions). Checked after publishing, so there is no gap: either Dispose's sweep sees
        // this session or this check sees Dispose - and HeadlessTerminalSession.Dispose is
        // idempotent if both do. Without it the child and its parse thread outlive the server.
        if (Volatile.Read(ref _disposed) != 0)
        {
            if (_sessions.TryRemove(id, out HeadlessTerminalSession? orphan)) orphan.Dispose();
            throw ServerStopping();
        }

        RestartSessionsChanged?.Invoke();
        return id;
    }

    private static MuxRequestException ServerStopping() =>
        new(MuxErrorCodes.SpawnFailed, "The server is shutting down.");

    internal ICollection<HeadlessTerminalSession> SessionsForCheckpoint() => _sessions.Values;

    /// <summary>
    /// A spawn's <see cref="SpawnParams.SessionId"/> as an id: the wire's "D" form, as every other id on it, and not
    /// the empty Guid (what a missing id reads as elsewhere, so a kill missing its id could name it). Anything else is
    /// refused as the request's own error - an invalid argument, like an impossible geometry - never by closing the
    /// connection every other pane shares.
    /// </summary>
    private static Guid RequestedSessionId(string requested) =>
        Guid.TryParseExact(requested, "D", out Guid id) && id != Guid.Empty
            ? id
            : throw new MuxRequestException(MuxErrorCodes.ProtocolError,
                $"sessionId must be a non-empty GUID in the \"D\" form (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx); got {requested.Length} characters that are not.");

    private static MuxRequestException SessionExists(Guid id) =>
        new(MuxErrorCodes.SessionExists, $"Session {id} already exists; this spawn is refused and that session left as it is.");

    internal SessionSummary[] ListSessions() =>
        _sessions.Values.Select(s => new SessionSummary
        {
            SessionId = s.Id,
            Title = s.Title,
            Command = s.Command,
            Arguments = s.Arguments,
            Cols = s.Cols,
            Rows = s.Rows,
            Running = !s.IsExited,
            ExitCode = s.ExitCode,
            AttachedClients = s.AttachedClients,
            InteractiveClients = s.InteractiveClients,
            Faulted = s.IsFaulted,
            RestoreState = s.RestoreState,
            PendingQuestion = s is
            {
                IsExited: false, IsFaulted: false,
                RestoreState: MuxSessionRestoreState.Live or MuxSessionRestoreState.ProgramResumed
            }
                ? s.ProgramResume?.PendingQuestion : null,
            DetachedByUser = s.DetachedByUser,
            Cwd = s.Cwd,
            RequiredImagePolicy = s.RequiredImagePolicy,
            RequiredSixelRasterPolicy = s.RequiredSixelRasterPolicy,
        }).ToArray();

    internal void Kill(Guid id, IMuxFrameSink? by = null, string? byClientKind = null)
    {
        HeadlessTerminalSession? session;
        lock (_lifecycleGate)
        {
            if (_acceptingStopped) throw ServerStopping();
            if (!_sessions.TryRemove(id, out session))
                throw new MuxRequestException(MuxErrorCodes.UnknownSession, $"No session {id}.");
        }

        session.Kill(by, byClientKind);

        // Kill queues the terminal exit behind whatever output is already queued, so attached
        // clients still get Exited in stream order. Dispose (which cancels first and would drop that
        // exit) only once the parse thread has worked through it: FlushAsync completes after the
        // exit item was processed - or dropped, if the session stopped some other way meanwhile.
        // Without this the removed session was never disposed: its queues, token source and child
        // handle were left to the finalizer.
        _ = session.FlushAsync().ContinueWith(
            _ =>
            {
                try { session.Dispose(); }
                catch (Exception ex) { Log($"[MuxServer] disposing killed session {id} failed: {ex.Message}"); }
            },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        RestartSessionsChanged?.Invoke();
    }

    /// <summary>
    /// Closes every other live connection that announced <paramref name="instanceId"/> (spec §2.5): the
    /// dead half-open twins of a reconnecting client. Takes no lock - <c>_connections</c> enumerates
    /// lock-free and <see cref="MuxServerConnection.Abort"/> takes only the victim's own gate - and
    /// uses the normal close path, so the twin's reader detaches its sinks exactly as for a dropped
    /// connection and the sessions keep running.
    /// </summary>
    internal void EvictTwins(MuxServerConnection keep, string instanceId)
    {
        foreach (MuxServerConnection other in _connections.Values)
        {
            if (ReferenceEquals(other, keep) || other.ClientInstanceId != instanceId) continue;
            // Log never throws (it swallows a failing host logger): this runs on the hello's parse thread.
            Log($"[MuxServer] connection {other.ConnectionId} superseded by {keep.ConnectionId} (same client instance).");
            other.Abort("superseded by a reconnect of the same client");
        }
    }

    /// <summary>
    /// Disconnects, as <c>client_too_slow</c>, every client that a session is waiting to resynchronise and whose
    /// connection has taken no bytes for <see cref="MuxServerOptions.LaggingClientStallTimeout"/>. For the host's
    /// periodic tick, like <see cref="ReapExitedSessions"/>: a connection is dropped only when two calls in a row
    /// find it at the same standstill, so a machine waking from sleep does not drop a client that is about to read.
    /// Returns how many were dropped.
    /// </summary>
    public int DropStalledClients() => DropStalledClients(Environment.TickCount64);

    /// <summary>Tests: <see cref="DropStalledClients()"/> as of <paramref name="nowTicks"/> (<see cref="Environment.TickCount64"/> units), so no test waits out a timeout.</summary>
    internal int DropStalledClients(long nowTicks)
    {
        long timeoutMs = (long)Options.LaggingClientStallTimeout.TotalMilliseconds;
        if (timeoutMs <= 0) return 0;
        return _connections.Values.Count(connection => connection.AbortIfLagStalled(nowTicks, timeoutMs)); // each one checked, the dropped counted
    }

    internal void OnConnectionClosed(MuxServerConnection connection)
    {
        _connections.TryRemove(connection.ConnectionId, out _);
        ConnectionClosed?.Invoke(connection);
    }

    /// <summary>Never throws: a caller's logger must not take down the thread (accept, reader, parse) that reports through it.</summary>
    internal void Log(string message)
    {
        // Reached from parse threads and catch clauses: a throwing host logger must not fault a
        // session or turn a report about one failure into a second, escaping one.
        try { Options.Log?.Invoke(message); }
        catch (Exception) { /* deliberately swallowed - see above */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _listener?.Dispose();
        _acceptThread?.Join(TimeSpan.FromSeconds(5));
        foreach (MuxServerConnection connection in _connections.Values) connection.Abort("server_shutdown");
        // TryRemove per key rather than dispose-all-then-Clear: a Clear would also drop a session a
        // late Spawn published after the sweep, without disposing it. (Spawn re-checks _disposed
        // after publishing and disposes its own session in that case.)
        foreach (Guid id in _sessions.Keys)
        {
            if (_sessions.TryRemove(id, out HeadlessTerminalSession? session)) session.Dispose();
        }

        _cts.Dispose();
    }

    /// <summary>True once the loop's end is the server's own doing (Dispose, idle shutdown), not a fault.</summary>
    private bool IsStoppingDeliberately
    {
        get
        {
            if (_cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return true;
            lock (_lifecycleGate) return _acceptingStopped;
        }
    }

    /// <summary>
    /// A failed accept never ends the loop: it is logged (rate-limited) and retried after a doubling
    /// pause, forever. Giving up here would strand shells a connected client is still using; whether
    /// a daemon nobody can reach should exit is the host's call (<see cref="AcceptFailingFor"/>).
    /// A listener that reports itself closed when we did not close it counts as a failure too.
    /// </summary>
    private void AcceptLoop()
    {
        CancellationToken token = _cts.Token;
        TimeSpan delay = Options.AcceptRetryInitialDelay;
        long failures = 0;
        long lastLoggedMs = 0;
        while (!token.IsCancellationRequested)
        {
            Stream? stream;
            Exception? failure = null;
            try
            {
                stream = _listener!.Accept(token);
            }
            catch (Exception) when (IsStoppingDeliberately)
            {
                // Dispose/idle shutdown tore the listener down under the accept: the normal end.
                return;
            }
            catch (Exception ex)
            {
                stream = null;
                failure = ex;
            }

            if (stream is null)
            {
                if (IsStoppingDeliberately) return;

                failures++;
                long now = Environment.TickCount64;
                Interlocked.CompareExchange(ref _acceptFailingSinceMs, now, 0);
                // The first failure of a streak in full, then at most one line per AcceptFailureLogInterval.
                if (failures == 1 || now - lastLoggedMs >= (long)Options.AcceptFailureLogInterval.TotalMilliseconds)
                {
                    lastLoggedMs = now;
                    Log(failure is null
                        ? $"[MuxServer] the listener closed unexpectedly ({failures} failed accepts in a row); retrying"
                        : $"[MuxServer] accept failed ({failures} in a row); retrying: {(failures == 1 ? failure.ToString() : failure.Message)}");
                }

                // Cancellable pause: Dispose must not wait out a backoff.
                if (token.WaitHandle.WaitOne(delay)) return;
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, Options.AcceptRetryMaxDelay.Ticks));
                continue;
            }

            if (failures > 0) Log($"[MuxServer] accepting again after {failures} failed accepts");
            failures = 0;
            delay = Options.AcceptRetryInitialDelay;
            Interlocked.Exchange(ref _acceptFailingSinceMs, 0);
            try
            {
                AcceptConnection(stream);
            }
            catch (Exception ex)
            {
                // One connection that could not be set up is that connection's problem, not the loop's.
                Log($"[MuxServer] setting up an accepted connection failed: {ex}");
                try { stream.Dispose(); }
                catch (Exception disposeEx) { Log($"[MuxServer] disposing that connection's stream failed: {disposeEx.Message}"); }
            }
        }
    }
}
