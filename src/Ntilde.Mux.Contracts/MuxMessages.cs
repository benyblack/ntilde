using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ntilde.Mux.Contracts;

public sealed record MuxRequest
{
    /// <summary>0 = no response wanted.</summary>
    public long Id { get; init; }
    public required string Method { get; init; }
    public JsonElement? Params { get; init; }
}

public sealed record MuxResponse
{
    /// <summary>0 with an <see cref="Error"/> = connection-level, sent just before the server closes.</summary>
    public long Id { get; init; }
    public JsonElement? Result { get; init; }
    public MuxError? Error { get; init; }
}

public sealed record MuxNotification
{
    public required string Method { get; init; }
    public JsonElement? Params { get; init; }
}

public sealed record MuxError
{
    public required string Code { get; init; }
    public required string Message { get; init; }
}

public sealed record MuxEmpty;

public sealed record HelloParams
{
    /// <summary>Maximum understood image policy (<c>PersistentImagePolicy</c>, #838); absent/zero means SIXEL only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaxImagePolicy { get; init; }

    /// <summary>Maximum understood SIXEL raster policy; absent/zero means legacy only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaxSixelRasterPolicy { get; init; }

    public int MinVersion { get; init; }
    public int MaxVersion { get; init; }
    public string ClientKind { get; init; } = string.Empty;

    /// <summary>Request byte-exact Input payloads; older daemons ignore this optional extension.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ByteInput { get; init; }

    /// <summary>
    /// The client accepts a resync: a <see cref="MuxFrameKind.Snapshot"/> frame with request id 0 for a session it is
    /// attached to, which replaces that session's state and stream position as an attach's snapshot does. A daemon
    /// sends one, instead of disconnecting the client as <c>client_too_slow</c>, when the client has fallen a whole
    /// output budget behind a session (Phase 1 spec §7, 2026-12-04). Additive: an older daemon ignores it and never
    /// sends one; a daemon never sends one to a client that did not offer this.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Resync { get; init; }

    /// <summary>
    /// Phase 4 (spec §2.5, additive; an older daemon ignores it): a stable id of the GUI instance.
    /// A hello carrying the same id as a live connection closes that connection first - after an SSH
    /// link drops, the daemon still holds the old half-open one with the GUI's sinks attached. Null
    /// never evicts; longer than 64 characters is ignored.
    /// </summary>
    public string? ClientInstanceId { get; init; }
}

public sealed record WelcomeResult
{
    /// <summary>Maximum understood image policy (<c>PersistentImagePolicy</c>, #838); absent/zero means SIXEL only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaxImagePolicy { get; init; }

    /// <summary>Maximum understood SIXEL raster policy; absent/zero means legacy only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaxSixelRasterPolicy { get; init; }

    public int Version { get; init; }
    public bool ForceConPtyFiltering { get; init; }

    /// <summary>
    /// The daemon's build version (informational, no build metadata). Absent from a daemon that predates it
    /// or was given none; null on the client then.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServerVersion { get; init; }

    /// <summary>
    /// True when the daemon has outlived the macOS login session it was started in (<c>LoginSession.HasEnded</c>): every
    /// shell it starts can no longer look up the user (<c>whoami</c> prints the uid, <c>ssh</c> refuses), so only a daemon
    /// started from the current login serves working shells. Probed at each hello. Absent - null on the client - when the
    /// login is live, on other platforms, and from a daemon that predates it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LoginSessionEnded { get; init; }

    /// <summary>Absent on older daemons, whose retention cannot be configured by a client.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MuxHistoryLimits? HistoryLimits { get; init; }

    /// <summary>Resize requests may update presentation without changing stream-owned geometry.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsPresentationOnly { get; init; }

    /// <summary>True only when this connection requested byte-exact Input. Absent means UTF-8 text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsByteInput { get; init; }

    /// <summary>Whether the daemon accepts committed keyboard text as a separate input frame.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsKeyboardText { get; init; }
}

/// <summary>What the client looks like: applied to the mux parser so its replies describe it.</summary>
public sealed record MuxPresentation
{
    /// <summary>Requested retained rows. Interactive requests raise the session high-water limit; null preserves policy.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxHistory { get; init; }
    public int Cols { get; init; }
    public int Rows { get; init; }
    public float CellWidthPx { get; init; }
    public float CellHeightPx { get; init; }
    /// <summary>Opt in to ordered SIXEL cell-size updates. Older peers omit this extension.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsSixelScrolling { get; init; }
    /// <summary>ARGB as <c>TermColor.ToUint()</c>; null = parser default.</summary>
    public uint? DefaultFg { get; init; }
    public uint? DefaultBg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? CursorColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? SelectionFg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? SelectionBg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? AnsiPalette { get; init; }
    public bool KittyKeyboardEnabled { get; init; } = true;

    /// <summary>Supported progressive enhancements; absent on older clients means disambiguation only (1).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? KittyKeyboardSupportedFlags { get; init; }

    /// <summary>
    /// True when this client's input path encodes xterm modifyOtherKeys (#829). Absent means it
    /// does not: older GUIs and the text client only ever send legacy key bytes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ModifyOtherKeysEnabled { get; init; }
}

/// <summary>The local fields of <c>TerminalSessionRequest</c>; SSH is not spawnable through the mux (spec §9.2).</summary>
public sealed record SpawnParams
{
    /// <summary>The session's image policy (<c>PersistentImagePolicy</c>, #838); absent/zero means SIXEL only. Never silently downgraded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredImagePolicy { get; init; }

    /// <summary>Required stream semantics; unsupported requirements must never silently downgrade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredSixelRasterPolicy { get; init; }

    /// <summary>Initial retained rows, capped by the daemon. Absent retains the legacy 10,000-row default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxHistory { get; init; }
    public required string Command { get; init; }
    public string Arguments { get; init; } = string.Empty;
    public string StartingDirectory { get; init; } = string.Empty;
    public int Cols { get; init; } = 80;
    public int Rows { get; init; } = 24;
    public IReadOnlyDictionary<string, string>? EnvironmentOverrides { get; init; }
    public bool SkipPowerShellPostLaunchInit { get; init; }
    public string Title { get; init; } = string.Empty;

    /// <summary>Spawning host's device-pixel metrics, applied before startup output; omitted by legacy callers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? CellWidthPx { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? CellHeightPx { get; init; }

    /// <summary>Spawning host's initial keyboard ceiling, before any attach; absent means flag 1.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? KittyKeyboardSupportedFlags { get; init; }

    /// <summary>Spawning host background ARGB before startup output; absent retains the dark fallback.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? DefaultBg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? DefaultFg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? CursorColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? SelectionFg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? SelectionBg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? AnsiPalette { get; init; }

    /// <summary>
    /// Phase 4 (spec §3, codex E1; additive): the id the new session takes, in the "D" form, chosen by the
    /// client so that a spawn whose reply is lost still names a session the client can end. Null (absent):
    /// the daemon picks one, as before. A string, not a <see cref="Guid"/>, for the reason
    /// <see cref="AttachParams.Mode"/> is one: a malformed value then gets a request-level error
    /// (<c>protocol_error</c>) rather than a malformed-params close of the whole connection. An id the
    /// daemon already has is refused (<see cref="MuxErrorCodes.SessionExists"/>). A daemon older than this
    /// member skips it (unknown members are ignored) and picks its own: the reply always carries the id used.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionId { get; init; }
}

public sealed record SpawnResult
{
    public Guid SessionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredSixelRasterPolicy { get; init; }

    /// <summary>The session's image policy (<c>PersistentImagePolicy</c>, #838); absent/zero means SIXEL only. Never silently downgraded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredImagePolicy { get; init; }
}

/// <summary>How the current daemon brought the session into existence.</summary>
public enum MuxSessionRestoreState
{
    Live = 0,
    ShellRestored = 1,
    ProgramRestarted = 2,
    ProgramResumed = 3,
    ShellFallback = 4,
}

/// <summary>A pending question the running program reported for this session.</summary>
public sealed record MuxPendingQuestion(Guid Id, string Text)
{
    public const int MaxTextLength = 500;
}

public sealed record SessionSummary
{
    /// <summary>Raster semantics required by the existing session.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredSixelRasterPolicy { get; init; }
    public Guid SessionId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Command { get; init; } = string.Empty;
    public string? Arguments { get; init; }
    public int Cols { get; init; }
    public int Rows { get; init; }
    public bool Running { get; init; }
    public int? ExitCode { get; init; }
    public int AttachedClients { get; init; }

    /// <summary>
    /// <see cref="AttachedClients"/> without read-only observers (v2). Omitted when 0, so a v1 peer sees
    /// exactly the v1 shape; a reader tells "0" from "not sent" by the negotiated version.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int InteractiveClients { get; init; }

    public bool Faulted { get; init; }

    /// <summary>Null when the daemon does not report restore outcomes. ProgramResumed requires a fresh confirmation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MuxSessionRestoreState? RestoreState { get; init; }

    /// <summary>A running program's current question, when one has been reported.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MuxPendingQuestion? PendingQuestion { get; init; }

    /// <summary>The last OSC 7 directory the mux parser saw; null when none (or a v1 daemon).</summary>
    public string? Cwd { get; init; }

    /// <summary>The detach that left the session with no subscribers was a user detach; cleared by the next attach. Startup adoption skips these.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] // only when true: a v1 peer sees exactly the v1 shape
    public bool DetachedByUser { get; init; }

    /// <summary>The session's image policy (#838), which an attach must name exactly; omitted when 0 (SIXEL only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredImagePolicy { get; init; }
}

public sealed record ListSessionsResult { public IReadOnlyList<SessionSummary> Sessions { get; init; } = []; }

public sealed record AttachParams
{
    /// <summary>The session's image policy (<c>PersistentImagePolicy</c>, #838); absent/zero means SIXEL only. Never silently downgraded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredImagePolicy { get; init; }

    /// <summary>Required stream semantics; unsupported requirements must never silently downgrade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredSixelRasterPolicy { get; init; }

    public Guid SessionId { get; init; }
    public int MaxScrollbackRows { get; init; }
    public required MuxPresentation Presentation { get; init; }

    /// <summary>
    /// <see cref="MuxAttachModes"/> wire string; null (absent) = shared, the v1 shape. A string, not a
    /// JSON enum: an unknown value then gets a request-level error rather than a malformed-params close.
    /// </summary>
    public string? Mode { get; init; }
}

public sealed record SessionIdParams { public Guid SessionId { get; init; } }

/// <summary>
/// Params of <c>detach</c>: <see cref="SessionIdParams"/> plus an optional, additive field (the
/// wire shape without it is exactly the old one).
/// </summary>
public sealed record DetachParams
{
    public Guid SessionId { get; init; }

    /// <summary>
    /// Set when the detach undoes one specific attach (the caller gave up on it, or refused its
    /// snapshot): the server ignores the detach if this connection has since sent a newer attach
    /// for the session, because that attach already reset the subscription and a detach landing
    /// after it would silently remove the newer one. Null = detach unconditionally.
    /// </summary>
    public long? AttachRequestId { get; init; }

    /// <summary>
    /// True when the user detached on purpose ("Pane: Detach", or Detach in the shared-close prompt).
    /// Null (absent) = an ordinary detach: the v1 shape. Clients send it only on v2 (spec §7.7).
    /// </summary>
    public bool? UserDetached { get; init; }
}

public sealed record ResizeParams
{
    /// <summary>Apply presentation settings without requesting a size. Send only when advertised by the welcome.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PresentationOnly { get; init; }
    public Guid SessionId { get; init; }
    public int Cols { get; init; }
    public int Rows { get; init; }
    public MuxPresentation? Presentation { get; init; }
}

public sealed record SessionInfoResult
{
    public bool Running { get; init; }
    public int? ExitCode { get; init; }
    public bool HasActiveChildProcesses { get; init; }
    public int? Pid { get; init; }
    public string? Title { get; init; }
    public string? Cwd { get; init; }
    public int? AttachedClients { get; init; }

    /// <summary>
    /// <see cref="AttachedClients"/> without read-only observers (Phase 4 spec §3, carry-over 9). The
    /// server fills it for a v2 peer only and null is never written, so a v1 peer sees the v1 shape.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InteractiveClients { get; init; }
}

/// <summary>Params of <see cref="MuxMethods.ReadScreen"/>.</summary>
public sealed record ReadScreenParams
{
    /// <summary>Required stream semantics; unsupported requirements must never silently downgrade.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RequiredSixelRasterPolicy { get; init; }

    public Guid SessionId { get; init; }

    /// <summary>Clamped by the daemon to 0..<see cref="MuxReadScreenLimits.MaxScrollbackRows"/>, never refused.</summary>
    public int MaxScrollbackRows { get; init; }
}

/// <summary>
/// Result of <see cref="MuxMethods.ReadScreen"/>: the screen, and the status <see cref="SessionInfoResult"/> reports,
/// taken together on the session's parse thread. This assembly is a leaf and cannot name the VT snapshot type, so the
/// screen travels as its serialized bytes (base64 in JSON, as <see cref="ExportFlightResult.Bytes"/>).
/// </summary>
public sealed record ReadScreenResult
{
    /// <summary><c>TerminalStateSerializer.ToBytes</c> of the session's snapshot; at most <see cref="MuxReadScreenLimits.MaxSnapshotBytes"/>.</summary>
    public byte[] Snapshot { get; init; } = [];

    public bool Running { get; init; }
    public int? ExitCode { get; init; }
    public bool HasActiveChildProcesses { get; init; }
    public int AttachedClients { get; init; }

    /// <summary><see cref="AttachedClients"/> without read-only observers; null for a v1 peer, as in <see cref="SessionInfoResult"/>.</summary>
    public int? InteractiveClients { get; init; }

    public string? Title { get; init; }
    public string? Cwd { get; init; }

    /// <summary>Wall-clock time (Unix milliseconds) the session last produced output; null before any.</summary>
    public long? LastOutputUnixMs { get; init; }
}

public static class MuxReadScreenLimits
{
    /// <summary>The most scrollback rows a <see cref="MuxMethods.ReadScreen"/> returns; a larger request is clamped.</summary>
    public const int MaxScrollbackRows = 2000;

    /// <summary>
    /// The largest serialized snapshot a <see cref="MuxMethods.ReadScreen"/> returns; a larger one is refused with
    /// <see cref="MuxErrorCodes.SnapshotTooLarge"/>, and a smaller row count may fit. It bounds what one read costs the
    /// daemon and the caller; base64 makes the reply about a third larger. A server charges the reply to the
    /// connection's snapshot account, as it does an attach's snapshot, never to its stream budget.
    /// </summary>
    public const int MaxSnapshotBytes = 4 * 1024 * 1024;
}

public sealed record StartRecordingParams
{
    public Guid SessionId { get; init; }
    public required string Path { get; init; }
}

public sealed record EnableFlightRecordingParams
{
    public Guid SessionId { get; init; }
    public long MaxBytes { get; init; }
}

/// <summary>Bytes, not a path, so a remote daemon (Phase 4) needs no change.</summary>
public sealed record ExportFlightResult
{
    public bool Exported { get; init; }
    public byte[]? Bytes { get; init; }
    public int EventCount { get; init; }
    public long FirstEventMs { get; init; }
    public long LastEventMs { get; init; }
    public bool TruncatedAtStart { get; init; }
}

public sealed record ExitedNotification
{
    public Guid SessionId { get; init; }
    public int ExitCode { get; init; }
}

/// <summary>Params of <see cref="MuxMethods.Faulted"/>.</summary>
public sealed record FaultedNotification
{
    public Guid SessionId { get; init; }

    /// <summary>Human-readable reason, for logs and the pane's banner; not machine-parsed. May be absent.</summary>
    public string? Message { get; init; }
}

/// <summary>Authoritative SIXEL cell size for opted-in peers, independent of advisory sharing events.</summary>
public sealed record SixelCellSizeNotification
{
    public Guid SessionId { get; init; }
    public float CellWidthPx { get; init; }
    public float CellHeightPx { get; init; }
}

/// <summary>Ordered keyboard state for opted-in peers.</summary>
public sealed record KeyboardCapabilitiesNotification
{
    public Guid SessionId { get; init; }
    public int SupportedFlags { get; init; }

    /// <summary>
    /// Whether every interactive client can encode xterm modifyOtherKeys (#829). Absent (an older
    /// daemon, which does not gate it) leaves the receiving client's own support unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ModifyOtherKeysSupported { get; init; }
}

/// <summary>Params of <see cref="MuxMethods.SessionChanged"/>: the session's facts after the change.</summary>
public sealed record SessionChangedNotification
{
    public Guid SessionId { get; init; }
    public int AttachedClients { get; init; }

    /// <summary>
    /// <see cref="AttachedClients"/> without read-only observers (Phase 4 spec §3, carry-over 9). 0 is
    /// written; null is not, so null on receipt means an older daemon that does not send it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InteractiveClients { get; init; }

    public string Title { get; init; } = string.Empty;
    public string? Cwd { get; init; }
}

/// <summary>Params of <see cref="MuxMethods.Killed"/>. <see cref="ByClientKind"/> is the killer's hello <c>clientKind</c>.</summary>
public sealed record KilledNotification
{
    public Guid SessionId { get; init; }
    public string ByClientKind { get; init; } = string.Empty;
}

/// <summary>
/// <c>mux/mux-endpoint.json</c> (spec §3): how a client finds a running daemon, and enough to tell a
/// live daemon from a recycled pid (<see cref="ProcessName"/>).
/// </summary>
public sealed record MuxEndpointDescriptor
{
    public int MinVersion { get; init; }
    public int MaxVersion { get; init; }
    /// <summary>Pipe name (Windows) or absolute socket path (Linux/macOS).</summary>
    public required string Endpoint { get; init; }
    public int Pid { get; init; }
    public required string ProcessName { get; init; }
    /// <summary>
    /// OS-specific start token from MuxDiscovery.GetProcessStartToken: /proc starttime clock ticks on
    /// Linux, UTC ticks elsewhere; only ever compared with a token taken on the same host. A recycled
    /// pid can carry the same process name (another ntilde, say), so the name alone cannot prove the
    /// process is still this daemon; the token can. Absent from descriptors written by older daemons.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StartTime { get; init; }

    /// <summary>The daemon's build version, so a GUI can tell a daemon left over from an older build. Absent from older daemons.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppVersion { get; init; }
}

/// <summary>Manual recording stopped after an I/O failure or pending-byte overflow.</summary>
public sealed record RecordingFailedNotification
{
    public Guid RecordingId { get; init; }
    public Guid SessionId { get; init; }
    public required string Kind { get; init; }
    public required string Message { get; init; }
}

/// <summary>Identity of the recorder that successfully opened its output file.</summary>
public sealed record StartRecordingResult
{
    public Guid RecordingId { get; init; }
}
