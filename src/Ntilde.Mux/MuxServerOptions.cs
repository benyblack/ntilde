using Ntilde.Mux.Contracts;

namespace Ntilde.Mux;

public sealed class MuxServerOptions
{
    public int MinProtocolVersion { get; init; } = MuxProtocol.MinSupportedVersion;
    public int MaxProtocolVersion { get; init; } = MuxProtocol.MaxSupportedVersion;

    /// <summary>Passed to every session's parser and reported in Welcome so clients parse identically.</summary>
    public bool ForceConPtyFiltering { get; init; } = OperatingSystem.IsWindows();

    /// <summary>The host's build version, reported in Welcome (<c>ServerVersion</c>) and the endpoint descriptor. Null/empty: none reported.</summary>
    public string? AppVersion { get; init; }

    /// <summary>
    /// Asked at each hello: whether the host has outlived its login session (<see cref="Daemon.LoginSession.HasEnded"/>),
    /// reported in Welcome (<c>LoginSessionEnded</c>) when true. Null: never reported (in-process servers, tests).
    /// </summary>
    public Func<bool>? LoginSessionEnded { get; init; }

    /// <summary>Server-side cap on an attach's <c>maxScrollbackRows</c> (spec §7).</summary>
    public int MaxAttachScrollbackRows { get; init; } = MuxHistoryLimits.DefaultMaxAttachRows;

    /// <summary>Ceiling on each session's retained-row high-water policy; separate from attach transfer.</summary>
    public int MaxSessionHistoryRows { get; init; } = MuxHistoryLimits.DefaultMaxRows;

    /// <summary>Retained scrollback cell-byte ceiling, also enforced during resize/reflow. Excludes viewport/metadata.</summary>
    public long MaxSessionScrollbackBytes { get; init; } = MuxHistoryLimits.DefaultMaxBytes;

    /// <summary>
    /// Stream bytes (Output, ResizeEvent, responses, notifications) queued-but-unwritten per client
    /// before it is disconnected as too slow. Snapshot frames, and the <c>readScreen</c> responses that
    /// carry one, are accounted separately, against <see cref="MaxQueuedSnapshotBytes"/>, so neither an
    /// attach nor a screen read costs the connection its budget (spec §7). For a client that accepts a
    /// resync (<c>HelloParams.Resync</c>), Output frames are counted on their own against this same figure,
    /// and running over it makes that session's subscriber skip ahead by snapshot instead of disconnecting
    /// the client.
    /// </summary>
    public long ClientSendBudgetBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// Sanity bound on snapshot bytes (Snapshot frames and <c>readScreen</c> responses) queued-but-unwritten
    /// per client. One is always accepted when none is queued (whatever its size); more are accepted while
    /// the total stays within this bound, so parallel attaches at GUI start-up fit. Over it: client_too_slow.
    /// </summary>
    public long MaxQueuedSnapshotBytes { get; init; } = 256L * 1024 * 1024;

    public int MaxSnapshotBytes { get; init; } = MuxProtocol.MaxFrameBytes - MuxFrames.SnapshotHeaderBytes;

    /// <summary>
    /// How long a connection may take no bytes at all while a session waits to resynchronise a subscriber on it
    /// before the client is disconnected as too slow (<see cref="MuxServer.DropStalledClients"/>). A client that
    /// accepts a resync is not dropped for being behind, so without this one that has stopped reading with its
    /// transport still open would stay attached for good, and an exited session it is attached to would never be
    /// reaped. A slow reader that still advances is not affected. Zero or negative: never.
    /// </summary>
    public TimeSpan LaggingClientStallTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The cap on a <c>readScreen</c> snapshot (serialized bytes): <see cref="MuxReadScreenLimits.MaxSnapshotBytes"/>.
    /// Tests lower it; it cannot be raised past that protocol cap.
    /// </summary>
    internal int MaxReadScreenBytes { get; init; } = MuxReadScreenLimits.MaxSnapshotBytes;

    public int MaxInboundFrameBytes { get; init; } = MuxProtocol.MaxFrameBytes;

    /// <summary>
    /// Largest grid (cols x rows) a peer may ask for through spawn, attach or resize. The headless
    /// buffer allocates eagerly, so this is what stands between a hostile geometry and an OOM in the
    /// daemon. Matches the client's default <c>MuxAttachLimits.MaxCells</c>, so nothing the server
    /// accepts makes a default client drop its connection (spec §7).
    /// </summary>
    public long MaxCells { get; init; } = 1_000_000;

    /// <summary>Largest single dimension (cols or rows) a peer may ask for.</summary>
    public int MaxDimension { get; init; } = 10_000;

    /// <summary>
    /// Server-owned ceiling on a session's flight-recorder budget: a peer's <c>maxBytes</c> is
    /// capped to this, since the recorder keeps that much output in the daemon's memory. Capped
    /// rather than refused - the request is fire-and-forget on the client, so a refusal would
    /// silently leave no recorder at all. 32 MiB is 16x the agent-host default of 2 MiB.
    /// </summary>
    public long MaxFlightRecordingBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>Per-session cap on input queued for a child that is not reading stdin (see <see cref="HeadlessSessionOptions.MaxQueuedInputBytes"/>).</summary>
    public long MaxQueuedInputBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Per-session bound on <c>sessionChanged</c> notifications (see <see cref="HeadlessSessionOptions.SessionChangedInterval"/>).</summary>
    public TimeSpan SessionChangedInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// First pause after a failed accept (a transient pipe/socket error). Doubles per consecutive
    /// failure up to <see cref="AcceptRetryMaxDelay"/>; a successful accept resets it.
    /// </summary>
    public TimeSpan AcceptRetryInitialDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Cap on the pause between accept retries.</summary>
    public TimeSpan AcceptRetryMaxDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// While accepts keep failing (the loop retries forever), at most one log line per this interval
    /// after the first. <see cref="TimeSpan.Zero"/> logs every failure.
    /// </summary>
    public TimeSpan AcceptFailureLogInterval { get; init; } = TimeSpan.FromSeconds(30);

    public Action<string>? Log { get; init; }
}
