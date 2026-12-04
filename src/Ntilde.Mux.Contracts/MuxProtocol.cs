namespace Ntilde.Mux.Contracts;

/// <summary>
/// Protocol constants for the multiplexer wire (spec §6). Frame = <c>u8 kind</c>,
/// <c>u32 payloadLength</c> little-endian, payload.
/// </summary>
public static class MuxProtocol
{
    public const int MinSupportedVersion = 1;
    public const int MaxSupportedVersion = 2;

    /// <summary>
    /// The first version with attach modes, <c>sessionChanged</c>, <c>killed</c> and
    /// <c>session_attached</c> (Phase 3 spec §2). Every v2 behaviour checks this one constant.
    /// </summary>
    public const int SessionEventsVersion = 2;

    /// <summary>Largest payload a frame may announce. A 10k-row 80x24 snapshot measured 12.9 MB in Phase 0.</summary>
    public const int MaxFrameBytes = 64 * 1024 * 1024;

    public const int FrameHeaderBytes = 5;

    /// <summary>
    /// The request id of a <see cref="MuxFrameKind.Snapshot"/> frame that answers no attach: a resync, which a daemon
    /// sends only to a client whose hello offered <see cref="HelloParams.Resync"/>. An attach never has this id
    /// (its reply is the snapshot, so it needs one of its own).
    /// </summary>
    public const long ResyncRequestId = 0;

    /// <summary>
    /// Real range negotiation (client and daemon builds drift): the highest version both sides
    /// speak, or null when the ranges do not overlap or either is inverted.
    /// </summary>
    public static int? NegotiateVersion(int serverMin, int serverMax, int clientMin, int clientMax)
    {
        if (serverMin > serverMax || clientMin > clientMax) return null;
        int high = Math.Min(serverMax, clientMax);
        int low = Math.Max(serverMin, clientMin);
        return high >= low ? high : null;
    }
}

public static class MuxErrorCodes
{
    public const string VersionMismatch = "version_mismatch";
    public const string UnknownSession = "unknown_session";
    public const string SessionExited = "session_exited";
    public const string FrameTooLarge = "frame_too_large";
    public const string SnapshotTooLarge = "snapshot_too_large";
    public const string ClientTooSlow = "client_too_slow";
    public const string ProtocolError = "protocol_error";
    public const string SpawnFailed = "spawn_failed";
    public const string RecordingOpenFailed = "recording_open_failed";
    public const string RecordingWriteFailed = "recording_write_failed";
    public const string RecordingOverflow = "recording_overflow";
    public const string RecordingFlushTimeout = "recording_flush_timeout";
    public const string Internal = "internal_error";

    /// <summary>Refuses <see cref="MuxAttachMode.IfUnattached"/> when another interactive client is already attached.</summary>
    public const string SessionAttached = "session_attached";

    /// <summary>
    /// Refuses a spawn whose <see cref="SpawnParams.SessionId"/> names a session the daemon already has
    /// (Phase 4 spec §3, codex E1; additive). Nothing is left running for the refused spawn, and the session that
    /// holds the id is left exactly as it was.
    /// </summary>
    public const string SessionExists = "session_exists";
}

public static class MuxMethods
{
    public const string Hello = "hello";
    public const string ListSessions = "listSessions";
    public const string Spawn = "spawn";
    public const string Attach = "attach";
    public const string Detach = "detach";
    public const string Kill = "kill";
    public const string Resize = "resize";
    public const string SessionInfo = "sessionInfo";
    public const string RecordingFailed = "recordingFailed";
    public const string StartRecording = "startRecording";
    public const string StopRecording = "stopRecording";
    public const string EnableFlightRecording = "enableFlightRecording";
    public const string DisableFlightRecording = "disableFlightRecording";
    public const string ExportFlight = "exportFlight";
    public const string Ping = "ping";

    /// <summary>Request: the daemon kills every session and exits (spec §4). Additive.</summary>
    public const string Shutdown = "shutdown";

    /// <summary>
    /// Request (Phase 5, optional): a session's headless screen and status for a caller that need not be attached
    /// (<see cref="ReadScreenParams"/> → <see cref="ReadScreenResult"/>). Optional on any negotiated version: a daemon
    /// older than it answers with a request-level <see cref="MuxErrorCodes.ProtocolError"/>, which a client reads as
    /// "unsupported", so a daemon that knows it never refuses with that code.
    /// </summary>
    public const string ReadScreen = "readScreen";

    /// <summary>Notification (server → client).</summary>
    public const string Exited = "exited";

    /// <summary>
    /// Notification (server → client): the session's headless parser failed, so the mux no longer
    /// vouches for its state. It is the last frame the client gets for that session - the server
    /// has already dropped the subscription - while the child itself may still be running.
    /// Additive: a client that does not know it ignores it and simply sees the stream stop.
    /// </summary>
    public const string Faulted = "faulted";

    /// <summary>
    /// Notification (server → v2 client): attached count, title or cwd changed; coalesced (Phase 3 spec §4).
    /// </summary>
    public const string SessionChanged = "sessionChanged";

    /// <summary>Ordered keyboard ceiling, before snapshot/output; only for peers advertising an explicit mask, including v1.</summary>
    public const string KeyboardCapabilities = "keyboardCapabilities";

    /// <summary>Authoritative device-pixel metrics before subsequent output, for SIXEL-aware subscribers on either version.</summary>
    public const string SixelCellSize = "sixelCellSize";

    /// <summary>Notification (server → v2 client): another client killed the session; precedes its <see cref="Exited"/>.</summary>
    public const string Killed = "killed";
}

public enum MuxFrameKind : byte
{
    Request = 0x01,
    Response = 0x02,
    Notification = 0x03,
    Input = 0x10,
    Output = 0x11,
    ResizeEvent = 0x12,
    Snapshot = 0x13,

    /// <summary>
    /// Server → client, only in a session whose image policy carries Kitty file transport (#887): the bytes of a <c>t=f</c> file the daemon read while parsing the chunk whose
    /// <see cref="Output"/> frame follows, or the fact that it could not read it. It precedes that output frame, so a client uses it at exactly that point of the stream.
    /// </summary>
    FileTransfer = 0x14,

    /// <summary>Client → server, with the Input payload layout. May be displayed locally under ANSI SRM.</summary>
    KeyboardText = 0x15,
}

/// <summary>A protocol-level failure carrying one of <see cref="MuxErrorCodes"/>.</summary>
public sealed class MuxProtocolException : Exception
{
    public MuxProtocolException() : this(MuxErrorCodes.ProtocolError, "Multiplexer protocol error.") { }
    public MuxProtocolException(string message) : this(MuxErrorCodes.ProtocolError, message) { }
    public MuxProtocolException(string message, Exception innerException) : this(MuxErrorCodes.ProtocolError, message, innerException) { }
    public MuxProtocolException(string code, string message) : base(message) => Code = code;
    public MuxProtocolException(string code, string message, Exception innerException) : base(message, innerException) => Code = code;

    public string Code { get; }
}
