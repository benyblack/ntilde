using Ntilde.Mux.Contracts;

namespace Ntilde.Mux;

public sealed class MuxClientOptions
{
    /// <summary>Maximum implemented stream policy offered to the daemon; legacy-only by default.</summary>
    public int MaxSixelRasterPolicy { get; init; }
    /// <summary>Highest <see cref="Ntilde.VT.PersistentImagePolicy"/> offered to the daemon (#838); SIXEL only by default.</summary>
    public int MaxImagePolicy { get; init; }
    public int MinProtocolVersion { get; init; } = MuxProtocol.MinSupportedVersion;
    public int MaxProtocolVersion { get; init; } = MuxProtocol.MaxSupportedVersion;
    public string ClientKind { get; init; } = "ntilde";
    /// <summary>Sent in the hello so a reconnect evicts its dead twin on the daemon; null opts out (spec §2.5).</summary>
    public string? ClientInstanceId { get; init; }
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many payload bytes may wait behind a full send queue (a stalled link) before the client gives the link up:
    /// a send never blocks its caller, so this bounds what a link that stops reading can hold. Past it the client
    /// disconnects (reason <c>send overflow</c>) and the host's reconnect or drop path takes over.
    /// </summary>
    public long MaxOverflowBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>
    /// Offered in the hello (<see cref="HelloParams.Resync"/>): a daemon this client has fallen behind may replace an
    /// attached session's state with a newer snapshot (<see cref="MuxClientSession.SnapshotReceived"/> is raised again,
    /// on the delivery thread, as for a re-attach) instead of disconnecting the client as too slow. False: the client
    /// is disconnected, as before the offer existed.
    /// </summary>
    public bool AcceptResync { get; init; } = true;

    public MuxAttachLimits AttachLimits { get; init; } = new();
    public Action<string>? Log { get; init; }
}

/// <summary>
/// What an attaching client is willing to adopt (closes #473). A rejection ceiling, never a clamp:
/// Cols is the base of every side-table key, so shrinking it would re-point entries, not refuse them.
/// Checked before <c>SnapshotReceived</c>, which is the only path to <c>TerminalStateTransfer.Restore</c>.
/// </summary>
public sealed class MuxAttachLimits
{
    /// <summary>Checked before deserialization.</summary>
    public int MaxSnapshotBytes { get; init; } = MuxProtocol.MaxFrameBytes;

    /// <summary>Visible grid, cols × rows.</summary>
    public long MaxCells { get; init; } = 1_000_000;

    public int MaxScrollbackRows { get; init; } = 50_000;
}
