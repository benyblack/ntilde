using Ntilde.Mux.Contracts;

namespace Ntilde.Mux;

public sealed class HeadlessSessionOptions
{
    /// <summary>Immutable buffer creation policy, installed before startup output is parsed.</summary>
    public int RequiredSixelRasterPolicy { get; init; }

    /// <summary>The session's <see cref="Ntilde.VT.PersistentImagePolicy"/> (#838), fixed for its lifetime.</summary>
    public int RequiredImagePolicy { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Command { get; init; } = string.Empty;
    public string? Arguments { get; init; }
    internal string? StartingDirectory { get; init; }
    internal MuxSessionRestoreState RestoreState { get; init; }
    internal bool DetachedByUser { get; init; }
    internal Daemon.ProgramResumeTracker? ProgramResume { get; init; }
    public int Cols { get; init; } = 80;
    public int Rows { get; init; } = 24;
    public int MaxHistory { get; init; } = MuxHistoryLimits.DefaultRows;
    public int MaxHistoryLimit { get; init; } = MuxHistoryLimits.DefaultMaxRows;
    public long MaxScrollbackBytes { get; init; } = MuxHistoryLimits.DefaultMaxBytes;
    /// <summary>Explicit, reported to clients in Welcome, so both halves of a snapshot parse identically.</summary>
    public bool ForceConPtyFiltering { get; init; } = OperatingSystem.IsWindows();
    public Action<string>? Log { get; init; }

    /// <summary>Spawning host's keyboard ceiling, applied before startup output is subscribed. Null means flag 1.</summary>
    public int? KittyKeyboardSupportedFlags { get; init; }
    /// <summary>Initial host background ARGB, applied before startup output is subscribed.</summary>
    public uint? DefaultBg { get; init; }
    public uint? DefaultFg { get; init; }
    public uint? CursorColor { get; init; }
    public uint? SelectionFg { get; init; }
    public uint? SelectionBg { get; init; }
    /// <summary>Sixteen host ANSI colors, independent of stream-owned overrides.</summary>
    public uint[]? AnsiPalette { get; init; }
    public float? CellWidthPx { get; init; }
    public float? CellHeightPx { get; init; }

    /// <summary>
    /// Input (UTF-16 bytes) queued for the child's stdin and not yet written; past it, further input
    /// is dropped rather than queued forever behind a child that has stopped reading (spec §4).
    /// </summary>
    public long MaxQueuedInputBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>At most one sessionChanged per this interval; later changes collapse into one trailing notification (spec §4).</summary>
    public TimeSpan SessionChangedInterval { get; init; } = TimeSpan.FromMilliseconds(100);
}
