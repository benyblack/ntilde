using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ntilde.VT
{
    /// <summary>
    /// Complete, transferable terminal state: enough for a second
    /// <see cref="TerminalBuffer"/> + <see cref="AnsiParser"/> to be dropped into a running
    /// session's position and see every subsequent byte the same way the original does.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="ReplaySnapshot"/>, which stays exactly as it is so recorded
    /// replay files keep working. That one covers the active viewport and a handful of modes,
    /// which is right for "redraw what the screen looked like"; this one covers the inactive
    /// screen, scrollback, tab stops, saved cursors, synchronized output, the kitty keyboard
    /// stacks, hyperlink identity and the parser's own position, which is what "resume applying
    /// bytes" needs.
    ///
    /// Two things are deliberately excluded, and a reader who finds them missing should read
    /// this rather than assume an oversight.
    ///
    /// <b>Bitmap handles</b>: handles are decoder-owned and not transferable. Opted-in persistent
    /// sessions carry bounded SIXEL source and placement, and the bytes Kitty and iTerm2 images were
    /// sent as (#838), instead of pixels; the importer decodes them again.
    ///
    /// <b>The process-local anchor of an OSC 133 mark.</b> A tracked mark is anchored by a
    /// <c>ScrollbackPages.Generation</c> value and an absolute row, a process-local epoch and a
    /// count of that process's evictions: neither means anything in the importing process, so
    /// neither is carried. The marks themselves are (<see cref="Shell"/>), as a row of the
    /// snapshot, and <see cref="TerminalBuffer.ImportState"/> anchors them again with the
    /// importer's own generation. They used to be dropped, on the ground that the next
    /// <c>OSC 133;B</c> re-arms them; a mux client that is resynchronised by snapshot at a prompt
    /// has no next <c>B</c> until the user runs something, and had no mark for that prompt. The
    /// kitty click-prompt region and the prompt-part marks are still not carried.
    /// </remarks>
    public sealed class TerminalStateSnapshot
    {
        /// <summary>Atomic OSC 66 rectangles. Main coordinates include the exported scrollback.</summary>
        [JsonPropertyName("text_sizing"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalTextSizingState>? TextSizing { get; set; }

        /// <summary>Bump when a field's meaning changes, not when one is added.</summary>
        public const int CurrentVersion = 1;

        /// <summary>Absent/zero is legacy. Required semantics are checked before mutation.</summary>
        [JsonPropertyName("required_sixel_raster"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RequiredSixelRasterPolicy { get; set; }

        [JsonPropertyName("native_sixel_cells"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SixelCellSize? NativeSixelCellMetrics { get; set; }

        [JsonPropertyName("v")] public int Version { get; set; } = CurrentVersion;
        [JsonPropertyName("cols")] public int Cols { get; set; }
        [JsonPropertyName("rows")] public int Rows { get; set; }

        /// <summary><c>Unsafe.SizeOf&lt;TerminalCell&gt;()</c> at export, validated on import.</summary>
        [JsonPropertyName("cells_sizeof")] public int CellsSizeOf { get; set; }

        /// <summary><c>TerminalCell.TerminalCellLayoutId</c> at export, validated on import.</summary>
        [JsonPropertyName("cells_layout_id")] public string? CellsLayoutId { get; set; }

        [JsonPropertyName("main")] public TerminalScreenState Main { get; set; } = new();
        [JsonPropertyName("alt")] public TerminalScreenState Alt { get; set; } = new();
        [JsonPropertyName("alt_active")] public bool IsAltScreenActive { get; set; }

        [JsonPropertyName("sb")] public TerminalScreenState Scrollback { get; set; } = new();
        [JsonPropertyName("sb_rows")] public int ScrollbackRowCount { get; set; }

        /// <summary>The export hit its row cap, so older rows are absent.</summary>
        [JsonPropertyName("sb_trunc")] public bool ScrollbackTruncated { get; set; }

        /// <summary>How many of the oldest scrollback rows the cap dropped.</summary>
        [JsonPropertyName("sb_dropped")] public int ScrollbackRowsDropped { get; set; }

        [JsonPropertyName("cx")] public int CursorCol { get; set; }
        [JsonPropertyName("cy")] public int CursorRow { get; set; }
        [JsonPropertyName("pw")] public bool IsPendingWrap { get; set; }
        [JsonPropertyName("sr_top")] public int ScrollTop { get; set; }
        [JsonPropertyName("sr_bottom")] public int ScrollBottom { get; set; }

        /// <summary>DECSLRM left margin, written only while narrower than the page; absent means the first column.</summary>
        [JsonPropertyName("lr_left"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LeftMargin { get; set; }

        /// <summary>DECSLRM right margin, written only while narrower than the page; absent means the last column.</summary>
        [JsonPropertyName("lr_right"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? RightMargin { get; set; }
        [JsonPropertyName("tabs")] public bool[] TabStops { get; set; } = [];

        [JsonPropertyName("saved_main")] public TerminalCursorState SavedCursorMain { get; set; } = new();
        [JsonPropertyName("saved_alt")] public TerminalCursorState SavedCursorAlt { get; set; } = new();
        [JsonPropertyName("screen_main")] public TerminalCursorState ScreenCursorMain { get; set; } = new();
        [JsonPropertyName("screen_alt")] public TerminalCursorState ScreenCursorAlt { get; set; } = new();
        [JsonPropertyName("restore_main_on_alt_exit")] public bool RestoreMainCursorOnAltExit { get; set; }

        /// <summary>Stream-owned color overrides and bounded stack; absent legacy state resets both.</summary>
        [JsonPropertyName("colors"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TerminalRuntimeColors? Colors { get; set; }

        /// <summary>XTPUSHSGR levels, oldest first; absent means an empty stack (every earlier payload).</summary>
        [JsonPropertyName("sgr_stack"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalSgrStackEntry>? SgrStack { get; set; }

        /// <summary>XTSAVE slots that hold a value; absent means every slot is empty (every earlier payload).</summary>
        [JsonPropertyName("saved_modes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalSavedModeEntry>? SavedModes { get; set; }

        [JsonPropertyName("sgr")] public TerminalSgrState Sgr { get; set; } = new();
        [JsonPropertyName("modes")] public TerminalModeState Modes { get; set; } = new();
        [JsonPropertyName("kitty_kbd")] public TerminalKittyKeyboardState KittyKeyboard { get; set; } = new();

        [JsonPropertyName("sync")] public bool IsSynchronizedOutput { get; set; }

        /// <summary><c>DateTime.UtcNow.Ticks</c> at the last BSU; drives the sync-output timeout.</summary>
        [JsonPropertyName("sync_start_ticks")] public long LastSyncStartUtcTicks { get; set; }

        [JsonPropertyName("grapheme")] public TerminalGraphemeState Grapheme { get; set; } = new();

        /// <summary>
        /// Every hyperlink any exported cell points at. Cells carry an index into this list, which
        /// is how OSC 8's reference-equality identity survives the wire: two cells with the same
        /// index are re-attached to the same instance on import.
        /// </summary>
        [JsonPropertyName("links")] public List<TerminalHyperlinkEntry> Hyperlinks { get; set; } = [];

        /// <summary>Index into <see cref="Hyperlinks"/> of the link the cursor is writing under, or -1.</summary>
        [JsonPropertyName("cur_link")] public int CurrentHyperlinkId { get; set; } = -1;

        /// <summary>
        /// Every underline style and color an exported cell carries (#270), one entry per distinct value.
        /// Cells carry an index into it, and the cells naming one index get one instance back.
        /// </summary>
        [JsonPropertyName("underlines")] public List<TerminalUnderlineEntry> Underlines { get; set; } = [];

        /// <summary>The parser's position in the stream. Applied with <c>AnsiParser.ImportState</c>.</summary>
        [JsonPropertyName("parser")] public AnsiParserState Parser { get; set; } = new();

        /// <summary>
        /// The partial UTF-8 code point the source's decoder was holding when this was taken;
        /// restored by terminal state transfer before the next output bytes arrive.
        /// </summary>
        [JsonPropertyName("tail")] public byte[]? DecoderTail { get; set; }

        /// <summary>
        /// Byte offset into the session's output stream that this snapshot corresponds to:
        /// the bytes already interpreted through this cut. The next unseen byte is at
        /// <c>StreamSeq + (DecoderTail?.Length ?? 0)</c>.
        /// </summary>
        [JsonPropertyName("seq")] public long StreamSeq { get; set; }

        /// <summary>Bounded SIXEL source and placement; absent on legacy or graphics-free snapshots.</summary>
        [JsonPropertyName("sixels"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalSixelImageState>? Sixels { get; set; }

        /// <summary>
        /// Retained Kitty images (#838): the bytes as sent and how, on either screen, whether placed or
        /// only transmitted. Absent where the exporter does not retain image sources.
        /// </summary>
        [JsonPropertyName("kitty_images"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalKittyImageState>? KittyImages { get; set; }

        /// <summary>Placements of <see cref="KittyImages"/>, each naming its image by index.</summary>
        [JsonPropertyName("kitty_placements"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalKittyPlacementState>? KittyPlacements { get; set; }

        /// <summary>
        /// The Kitty image-id allocator (the last id handed to an <c>I=</c>-only transmission), so ids
        /// allocated after a restore match the ones the source would have allocated.
        /// </summary>
        [JsonPropertyName("kitty_next_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public uint KittyNextImageId { get; set; }

        /// <summary>Retained iTerm2 inline images (#838) and their placements.</summary>
        [JsonPropertyName("iterm_images"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalITermImageState>? ITermImages { get; set; }

        /// <summary>
        /// The OSC 133 state at the cut: the buffer's tracked marks in the snapshot's own row numbering, and the
        /// lifecycle facts the caller adds. Absent when there is none to carry (no shell integration, or an exporter
        /// from before it was carried), in which case an import clears the destination's marks.
        /// </summary>
        [JsonPropertyName("shell"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TerminalShellIntegrationState? Shell { get; set; }

        /// <summary>
        /// The working directory the stream last reported (OSC 7, OSC 633 <c>P;Cwd=</c>), as the exporter's parser
        /// raised it. Left for the caller to fill, as <see cref="Parser"/> is: the parser raises a callback and keeps
        /// no copy. Null when the stream reported none, or the exporter does not carry it.
        /// </summary>
        [JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? WorkingDirectory { get; set; }

        /// <summary>
        /// Whether the stream has requested a window title at all (OSC 0/2), which <see cref="AnsiParserState.WindowTitle"/>
        /// cannot say: it is empty both for no request and for an explicitly empty one. Left for the caller to fill, as
        /// <see cref="WorkingDirectory"/> is. False when none was requested, or the exporter does not carry it.
        /// </summary>
        [JsonPropertyName("title_set"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool TitleRequested { get; set; }
    }

    /// <summary>
    /// OSC 133 shell-integration state at a snapshot's cut.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The three buffer-owned members (<see cref="CommandStart"/>, <see cref="CommandOutputStart"/>,
    /// <see cref="IsAcceptingCommandInput"/>) are written by <see cref="TerminalBuffer.ExportState(int)"/> and applied
    /// by <see cref="TerminalBuffer.ImportState"/>. A mark travels as a row in the snapshot's numbering, never as the
    /// exporter's <c>ScrollbackPages.Generation</c> and absolute row, which mean nothing in another process: the
    /// importer anchors it again with its own.
    /// </para>
    /// <para>
    /// The lifecycle members (<see cref="Sequence"/>, <see cref="Marks"/>, <see cref="LostThrough"/>,
    /// <see cref="ExitCode"/>) are left for the caller to fill, as <see cref="TerminalStateSnapshot.Parser"/> is.
    /// The buffer does not track them, and an import ignores them: they are for a host that must bring its own
    /// command bookkeeping in step with a stream it did not parse, by raising the marks it has not seen.
    /// </para>
    /// </remarks>
    public sealed class TerminalShellIntegrationState
    {
        /// <summary>No lifecycle mark has been seen (or the exporter does not say).</summary>
        public const int PhaseNone = 0;

        /// <summary>The last lifecycle mark was <c>A</c>: a prompt is being printed.</summary>
        public const int PhasePrompt = 1;

        /// <summary>The last lifecycle mark was <c>B</c>: the shell waits in its line editor.</summary>
        public const int PhaseInput = 2;

        /// <summary>The last lifecycle mark was <c>C</c>: a command is running.</summary>
        public const int PhaseRunning = 3;

        /// <summary>The last lifecycle mark was <c>D</c>: a command finished and no prompt has followed.</summary>
        public const int PhaseFinished = 4;

        /// <summary>The tracked <c>OSC 133;B</c> mark, when the snapshot's rows still hold its line.</summary>
        [JsonPropertyName("start"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TerminalShellMarkState? CommandStart { get; set; }

        /// <summary>Where the running command's output began, when the snapshot's rows still hold that line.</summary>
        [JsonPropertyName("output"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TerminalShellMarkState? CommandOutputStart { get; set; }

        /// <summary><c>TerminalBuffer.IsAcceptingCommandInput</c> at the cut.</summary>
        [JsonPropertyName("input"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsAcceptingCommandInput { get; set; }

        /// <summary>
        /// Which stream <see cref="Sequence"/> counts: one per shell the exporter hosted. A session id can outlive its shell
        /// (a daemon that restarts starts a fresh one under the saved id), and a reader's count of the old shell's marks says
        /// nothing about the new one's.
        /// </summary>
        [JsonPropertyName("stream"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Guid? Stream { get; set; }

        /// <summary>
        /// How many lifecycle marks (<c>A</c>, <c>B</c>, <c>C</c> and <c>D</c>) the stream has carried: the number of the
        /// newest one, which <see cref="TerminalShellLifecycleMark.Sequence"/> counts from. A reader that counted the
        /// marks of the same stream itself knows which of <see cref="Marks"/> it has not seen: those numbered above its count.
        /// </summary>
        [JsonPropertyName("seq"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long Sequence { get; set; }

        /// <summary>
        /// The newest lifecycle marks, oldest first and each in the order the stream carried it; the last one says where the
        /// shell is in its cycle. Bounded: see <see cref="LostThrough"/>. A prompt mark that a newer one of the same prompt
        /// replaced (a repaint) is not kept, which leaves gaps in the numbers and loses nothing a reader acts on.
        /// </summary>
        [JsonPropertyName("marks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalShellLifecycleMark>? Marks { get; set; }

        /// <summary>
        /// The number of the newest <c>C</c> or <c>D</c> mark that no longer fits <see cref="Marks"/>; zero when none was
        /// dropped. A reader that has seen fewer marks than this has missed commands that are not in the list.
        /// </summary>
        [JsonPropertyName("lost"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long LostThrough { get; set; }

        /// <summary>
        /// The last exit code a <c>D</c> has carried since the latest <c>C</c>: null while a command runs, and when none
        /// has carried one. It is what a pane shows as the last command's exit code.
        /// </summary>
        [JsonPropertyName("exit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ExitCode { get; set; }
    }

    /// <summary>One OSC 133 lifecycle mark of a session's stream, as the exporter's parser raised it.</summary>
    public sealed class TerminalShellLifecycleMark
    {
        /// <summary>Its number in the stream: the first mark is 1.</summary>
        [JsonPropertyName("s")] public long Sequence { get; set; }

        /// <summary>
        /// Which mark: <see cref="TerminalShellIntegrationState.PhasePrompt"/> (<c>A</c>),
        /// <see cref="TerminalShellIntegrationState.PhaseInput"/> (<c>B</c>),
        /// <see cref="TerminalShellIntegrationState.PhaseRunning"/> (<c>C</c>) or
        /// <see cref="TerminalShellIntegrationState.PhaseFinished"/> (<c>D</c>).
        /// </summary>
        [JsonPropertyName("k")] public int Kind { get; set; }

        /// <summary>For a <c>D</c>: the exit code it carried, when it carried one.</summary>
        [JsonPropertyName("x"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ExitCode { get; set; }

        /// <summary>
        /// For a <c>D</c> that ends a command whose <c>C</c> the exporter saw: how long it took, in milliseconds. What the
        /// <c>D</c> reported, or else what the exporter measured from the <c>C</c>.
        /// </summary>
        [JsonPropertyName("d"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? DurationMs { get; set; }
    }

    /// <summary>
    /// One tracked mark in a snapshot. <see cref="Row"/> counts from the first exported scrollback row (main screen),
    /// or from the top of the alternate screen (<see cref="IsAltScreen"/>).
    /// </summary>
    public sealed class TerminalShellMarkState
    {
        [JsonPropertyName("row")] public int Row { get; set; }
        [JsonPropertyName("col")] public int Column { get; set; }
        [JsonPropertyName("alt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsAltScreen { get; set; }
    }

    /// <summary>A retained Kitty image: what was sent, and the size its header declared.</summary>
    public sealed class TerminalKittyImageState
    {
        [JsonPropertyName("id")] public uint Id { get; set; }
        [JsonPropertyName("number")] public uint Number { get; set; }
        [JsonPropertyName("alt")] public bool Alt { get; set; }
        /// <summary>Kitty <c>f=</c>: 24 or 32 for raw pixels, 0 or 100 for a container.</summary>
        [JsonPropertyName("format")] public int Format { get; set; }
        /// <summary>Kitty <c>o=z</c>: <see cref="Data"/> is a zlib stream.</summary>
        [JsonPropertyName("compressed")] public bool Compressed { get; set; }
        [JsonPropertyName("raw_w")] public int RawWidth { get; set; }
        [JsonPropertyName("raw_h")] public int RawHeight { get; set; }
        /// <summary>Pixel size from the header (or <c>s=</c>/<c>v=</c>); checked again on import.</summary>
        [JsonPropertyName("w")] public int Width { get; set; }
        [JsonPropertyName("h")] public int Height { get; set; }
        /// <summary>
        /// The bytes as sent; empty when the source budget evicted them. The image still exists, holding its cells and
        /// drawing nothing, so it is carried anyway: a later placement must find it on every side.
        /// </summary>
        [JsonPropertyName("data")] public byte[] Data { get; set; } = [];
        /// <summary>Position in the source budget's eviction order (oldest first); absent when unknown.</summary>
        [JsonPropertyName("src"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SourceOrder { get; set; }

        /// <summary>
        /// The frames and playback state of an animated image (persistent image policy 3, #1017); absent for a still image, so a snapshot of one is
        /// byte-for-byte what it was before animation was carried. A session whose policy predates frames refuses a snapshot that has it.
        /// </summary>
        [JsonPropertyName("animation"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TerminalKittyAnimationState? Animation { get; set; }

        /// <summary>
        /// The image's virtual placements (persistent image policy 5, #989): the grids Unicode placeholder cells fit it into. Absent when it has none, so a snapshot of
        /// an image without them is byte-for-byte what it was before they were carried. A session whose policy predates them refuses a snapshot that has them.
        /// </summary>
        [JsonPropertyName("virtual"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<TerminalKittyVirtualPlacementState>? VirtualPlacements { get; set; }
    }

    /// <summary>A virtual placement of a retained Kitty image: invisible, it only sizes the grid its placeholder cells show tiles of.</summary>
    public sealed class TerminalKittyVirtualPlacementState
    {
        /// <summary>Kitty <c>p=</c>; 0 when the placement has none.</summary>
        [JsonPropertyName("placement")] public uint Placement { get; set; }
        [JsonPropertyName("cols")] public int Columns { get; set; }
        [JsonPropertyName("rows")] public int Rows { get; set; }
    }

    /// <summary>The playback state and frames of one retained Kitty image.</summary>
    public sealed class TerminalKittyAnimationState
    {
        /// <summary>Kitty <c>a=a,s=</c>: 1 stopped, 2 loading (run, waiting for more frames), 3 running.</summary>
        [JsonPropertyName("state")] public int State { get; set; }
        /// <summary>Zero-based frame the playhead is in.</summary>
        [JsonPropertyName("current")] public int Current { get; set; }
        /// <summary>Zero-based frame whose pixels are shown.</summary>
        [JsonPropertyName("displayed")] public int Displayed { get; set; }
        /// <summary>Passes left after the current one; negative is infinite.</summary>
        [JsonPropertyName("loops")] public int LoopsRemaining { get; set; }
        /// <summary>Milliseconds the current frame had been up when the snapshot was taken; the restoring side resumes the clock from it.</summary>
        [JsonPropertyName("elapsed_ms")] public long ElapsedMs { get; set; }
        /// <summary>Loading mode, parked on the last frame until another arrives.</summary>
        [JsonPropertyName("waiting"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Waiting { get; set; }
        /// <summary>Every frame, the root first.</summary>
        [JsonPropertyName("frames")] public List<TerminalKittyFrameState> Frames { get; set; } = [];
    }

    /// <summary>One frame of a retained Kitty animation.</summary>
    public sealed class TerminalKittyFrameState
    {
        /// <summary>Milliseconds the frame is shown; negative is gapless, zero uses the default.</summary>
        [JsonPropertyName("gap")] public int Gap { get; set; }
        /// <summary>
        /// The root frame only: its pixels were replaced by an edit (<c>a=f,r=1</c>) and are carried in <see cref="Data"/>. An unedited root is the
        /// image's own bytes and carries none.
        /// </summary>
        [JsonPropertyName("edited"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Edited { get; set; }
        /// <summary>
        /// The frame's pixels packed by the VT frame codec; empty when the source budget evicted them (the frame still holds its gap and place, and draws nothing).
        /// </summary>
        [JsonPropertyName("data")] public byte[] Data { get; set; } = [];
        /// <summary>Position in the source budget's eviction order (oldest first); absent when unknown.</summary>
        [JsonPropertyName("src"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? SourceOrder { get; set; }
    }

    /// <summary>A placement of a retained Kitty image, in the same coordinates as SIXEL placements.</summary>
    public sealed class TerminalKittyPlacementState
    {
        /// <summary>Index into <see cref="TerminalStateSnapshot.KittyImages"/>.</summary>
        [JsonPropertyName("image")] public int Image { get; set; }
        /// <summary>Kitty <c>p=</c>; 0 when the placement has none.</summary>
        [JsonPropertyName("placement")] public uint Placement { get; set; }
        [JsonPropertyName("x")] public int X { get; set; }
        [JsonPropertyName("y")] public int Y { get; set; }
        [JsonPropertyName("cw")] public int Width { get; set; }
        [JsonPropertyName("ch")] public int Height { get; set; }
        [JsonPropertyName("top")] public int ClipTop { get; set; }
        [JsonPropertyName("bottom")] public int ClipBottom { get; set; }
        [JsonPropertyName("right")] public int ClipRight { get; set; }
        [JsonPropertyName("preserve")] public bool PreserveAspectRatio { get; set; }
        /// <summary>
        /// Position among all exported placements (SIXEL, Kitty, iTerm2), so a restore keeps which image
        /// is drawn over which; absent on older snapshots.
        /// </summary>
        [JsonPropertyName("z"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Order { get; set; }
    }

    /// <summary>A retained iTerm2 inline image and its placement.</summary>
    public sealed class TerminalITermImageState
    {
        /// <summary>The bytes as sent; empty when the source budget evicted them (the placement still holds its cells).</summary>
        [JsonPropertyName("data")] public byte[] Data { get; set; } = [];
        /// <summary>Position in the source budget's eviction order (oldest first); absent when unknown.</summary>
        [JsonPropertyName("src"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SourceOrder { get; set; }

        /// <summary>Pixel size from the header; checked again on import.</summary>
        [JsonPropertyName("w")] public int PixelWidth { get; set; }
        [JsonPropertyName("h")] public int PixelHeight { get; set; }
        [JsonPropertyName("x")] public int X { get; set; }
        [JsonPropertyName("y")] public int Y { get; set; }
        [JsonPropertyName("cw")] public int Width { get; set; }
        [JsonPropertyName("ch")] public int Height { get; set; }
        [JsonPropertyName("alt")] public bool Alt { get; set; }
        [JsonPropertyName("top")] public int ClipTop { get; set; }
        [JsonPropertyName("bottom")] public int ClipBottom { get; set; }
        [JsonPropertyName("right")] public int ClipRight { get; set; }
        [JsonPropertyName("preserve")] public bool PreserveAspectRatio { get; set; }
        /// <summary>
        /// Position among all exported placements (SIXEL, Kitty, iTerm2), so a restore keeps which image
        /// is drawn over which; absent on older snapshots.
        /// </summary>
        [JsonPropertyName("z"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Order { get; set; }
    }

    public sealed class TerminalSixelImageState
    {
        /// <summary>Absent native intent preserves legacy whole-cell sizing.</summary>
        [JsonPropertyName("native_raster"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SixelRasterIntent? NativeRaster { get; set; }

        /// <summary>Retains native layout and encoded source from a placement that owns no raster allocation.</summary>
        [JsonPropertyName("source_only"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool SourceOnly { get; set; }

        [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
        [JsonPropertyName("x")] public int X { get; set; }
        [JsonPropertyName("y")] public int Y { get; set; }
        [JsonPropertyName("w")] public int Width { get; set; }
        [JsonPropertyName("h")] public int Height { get; set; }
        [JsonPropertyName("alt")] public bool Alt { get; set; }
        [JsonPropertyName("top")] public int ClipTop { get; set; }
        [JsonPropertyName("bottom")] public int ClipBottom { get; set; }
        [JsonPropertyName("right")] public int ClipRight { get; set; }
        /// <summary>
        /// Position among all exported placements (SIXEL, Kitty, iTerm2), so a restore keeps which image
        /// is drawn over which; absent on older snapshots.
        /// </summary>
        [JsonPropertyName("z"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Order { get; set; }
    }

    /// <summary>One screen's (or the scrollback's) cells and per-row side tables.</summary>
    public sealed class TerminalScreenState
    {
        /// <summary>Row-major <c>TerminalCell[]</c> blob, base64 of the blittable bytes.</summary>
        [JsonPropertyName("cells")] public string? CellsBase64 { get; set; }

        [JsonPropertyName("wrap")] public bool[]? RowWraps { get; set; }

        /// <summary>Content columns of soft-wrapped rows; -1 means legacy/full row.</summary>
        [JsonPropertyName("wrap_cols")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? RowWrapColumns { get; set; }

        /// <summary>Conservative authored extent per row; absent legacy data retains every column.</summary>
        [JsonPropertyName("written_cols")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? RowWrittenColumns { get; set; }

        /// <summary>
        /// The VT100 line attribute of each row, as <see cref="LineSize"/> ordinals; absent when every row is single
        /// width, which is also how data from before the attribute existed reads.
        /// </summary>
        [JsonPropertyName("line_sizes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? RowLineSizes { get; set; }

        /// <summary>Extended grapheme clusters keyed by <c>row * cols + col</c>.</summary>
        [JsonPropertyName("ext")] public Dictionary<int, string>? ExtendedText { get; set; }

        /// <summary>
        /// Index into <see cref="TerminalStateSnapshot.Hyperlinks"/> keyed by
        /// <c>row * cols + col</c>.
        /// </summary>
        [JsonPropertyName("links")] public Dictionary<int, int>? LinkIds { get; set; }

        /// <summary>
        /// Index into <see cref="TerminalStateSnapshot.Underlines"/> keyed by <c>row * cols + col</c> (#270).
        /// </summary>
        [JsonPropertyName("ul")] public Dictionary<int, int>? UnderlineIds { get; set; }

        /// <summary>DECSCA-protected cells as ascending <c>row * cols + col</c> keys; absent when none.</summary>
        [JsonPropertyName("prot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? ProtectedCells { get; set; }
    }

    /// <summary>A DECSC-style saved cursor, mirroring <see cref="CursorState"/>.</summary>
    public sealed class TerminalCursorState
    {
        [JsonPropertyName("decom"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? OriginMode { get; set; }
        [JsonPropertyName("gsets"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int[]? Charsets { get; set; }
        [JsonPropertyName("gl")] public int Gl { get; set; }
        [JsonPropertyName("gr"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Gr { get; set; }
        [JsonPropertyName("ss"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int SingleShift { get; set; }
        [JsonPropertyName("row")] public int Row { get; set; }
        [JsonPropertyName("col")] public int Col { get; set; }
        [JsonPropertyName("sgr")] public TerminalSgrState Sgr { get; set; } = new();
        [JsonPropertyName("pw")] public bool IsPendingWrap { get; set; }
    }

    /// <summary>One XTPUSHSGR level: which attributes it saved (a bit per documented parameter) and the pen they were read from.</summary>
    public sealed class TerminalSgrStackEntry
    {
        [JsonPropertyName("mask")] public int Mask { get; set; }
        [JsonPropertyName("pen")] public TerminalSgrState Pen { get; set; } = new();
    }

    /// <summary>One XTSAVE slot: the slot's mode (the lowest mode of a shared slot) and the value saved there.</summary>
    public sealed class TerminalSavedModeEntry
    {
        [JsonPropertyName("mode")] public int Mode { get; set; }
        [JsonPropertyName("value")] public int Value { get; set; }
    }

    /// <summary>The SGR attribute set, shared by the live style and the saved cursors.</summary>
    public sealed class TerminalSgrState
    {
        [JsonPropertyName("fg")] public uint Foreground { get; set; }
        [JsonPropertyName("bg")] public uint Background { get; set; }
        [JsonPropertyName("fgi")] public short FgIndex { get; set; } = -1;
        [JsonPropertyName("bgi")] public short BgIndex { get; set; } = -1;
        [JsonPropertyName("dfg")] public bool IsDefaultForeground { get; set; } = true;
        [JsonPropertyName("dbg")] public bool IsDefaultBackground { get; set; } = true;
        [JsonPropertyName("inv")] public bool IsInverse { get; set; }
        [JsonPropertyName("bold")] public bool IsBold { get; set; }
        [JsonPropertyName("faint")] public bool IsFaint { get; set; }
        [JsonPropertyName("italic")] public bool IsItalic { get; set; }
        [JsonPropertyName("ul")] public bool IsUnderline { get; set; }
        [JsonPropertyName("ol"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsOverline { get; set; }

        /// <summary>DECSCA protection of newly written characters; absent (false) in snapshots made before it.</summary>
        [JsonPropertyName("dsca"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsCharacterProtected { get; set; }

        /// <summary>The underline's style (#270), an <c>UnderlineStyle</c> value; 1 (straight) when absent.</summary>
        [JsonPropertyName("uls")] public byte UnderlineStyle { get; set; } = 1;

        /// <summary>SGR 58's RGB underline color, as <c>TermColor.ToUint</c> gives it, or null.</summary>
        [JsonPropertyName("ulc")] public uint? UnderlineColor { get; set; }

        /// <summary>SGR 58's palette underline color, or -1.</summary>
        [JsonPropertyName("uli")] public short UnderlineColorIndex { get; set; } = -1;
        [JsonPropertyName("blink")] public bool IsBlink { get; set; }
        [JsonPropertyName("strike")] public bool IsStrikethrough { get; set; }
        [JsonPropertyName("hidden")] public bool IsHidden { get; set; }
    }

    /// <summary>
    /// Every property of <see cref="ModeState"/> except the kitty stacks and the host-owned
    /// <see cref="ModeState.AlternateScrollDefault"/> (modifyOtherKeys included).
    /// </summary>
    public sealed class TerminalModeState
    {
        [JsonPropertyName("m_9")] public bool MouseModeX10PressOnly { get; set; }
        [JsonPropertyName("m_x10")] public bool MouseModeX10 { get; set; }
        [JsonPropertyName("m_btn")] public bool MouseModeButtonEvent { get; set; }
        [JsonPropertyName("m_any")] public bool MouseModeAnyEvent { get; set; }
        [JsonPropertyName("m_sgr")] public bool MouseModeSGR { get; set; }
        /// <summary>UTF-8 coordinate encoding (?1005). Absent in older payloads, which reads as off.</summary>
        [JsonPropertyName("m_utf8"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? MouseModeUtf8 { get; set; }
        /// <summary>urxvt coordinate encoding (?1015). Absent in older payloads, which reads as off.</summary>
        [JsonPropertyName("m_urxvt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? MouseModeUrxvt { get; set; }
        /// <summary>SGR-Pixels coordinate encoding (?1016). Absent in older payloads, which reads as off.</summary>
        [JsonPropertyName("m_pixel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? MouseModePixel { get; set; }
        [JsonPropertyName("vt52"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsVt52 { get; set; }
        [JsonPropertyName("ckm")] public bool IsApplicationCursorKeys { get; set; }
        [JsonPropertyName("kap")] public bool IsApplicationKeypad { get; set; }
        [JsonPropertyName("bkm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsBackarrowKeyMode { get; set; }
        [JsonPropertyName("awm")] public bool IsAutoWrapMode { get; set; } = true;
        /// <summary>Reverse-wraparound (?45). Absent in older payloads, which reads as off.</summary>
        [JsonPropertyName("rwm")] public bool IsReverseWrapMode { get; set; }
        [JsonPropertyName("decom")] public bool IsOriginMode { get; set; }
        /// <summary>DECSCNM (?5). Absent in older payloads, which reads as normal video.</summary>
        [JsonPropertyName("decscnm")] public bool IsReverseVideo { get; set; }
        [JsonPropertyName("sixel_display")] public bool IsSixelDisplayMode { get; set; }
        [JsonPropertyName("focus")] public bool IsFocusEventReporting { get; set; }
        [JsonPropertyName("bp")] public bool IsBracketedPasteMode { get; set; }
        [JsonPropertyName("mime_paste")] public bool IsClipboardPasteMode { get; set; }
        [JsonPropertyName("cv")] public bool IsCursorVisible { get; set; } = true;
        [JsonPropertyName("cblink")] public bool IsCursorBlinkEnabled { get; set; } = true;
        [JsonPropertyName("cstyle")] public int CursorStyle { get; set; }
        [JsonPropertyName("cdefault"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? CursorStyleIsDefault { get; set; }
        [JsonPropertyName("irm")] public bool IsInsertMode { get; set; }
        [JsonPropertyName("lnm")] public bool IsLineFeedNewLineMode { get; set; }
        [JsonPropertyName("srm")] public bool IsEchoEnabled { get; set; } = true;
        [JsonPropertyName("local_echo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsLocalEchoEnabled { get; set; }

        /// <summary>
        /// xterm modifyOtherKeys level of the main screen (0-3). Optional: absent from legacy
        /// peers, which never negotiated it, and imported as 0. Which screen's level is live
        /// follows <see cref="TerminalStateSnapshot.IsAltScreenActive"/>.
        /// </summary>
        [JsonPropertyName("mok_main"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ModifyOtherKeysMain { get; set; }

        /// <summary>xterm modifyOtherKeys level of the alternate screen (0-3); see <see cref="ModifyOtherKeysMain"/>.</summary>
        [JsonPropertyName("mok_alt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ModifyOtherKeysAlt { get; set; }

        /// <summary>
        /// ?1007 as the application set it; null (absent) means "never set since RIS", so the
        /// importing host's own default applies. Legacy payloads lack it and read as null.
        /// </summary>
        [JsonPropertyName("alt_scroll"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AlternateScrollOverride { get; set; }

        /// <summary>
        /// DECSACE rectangle extent (Ps 2). Written only while the rectangle is selected; absent means the stream default,
        /// which is what every legacy payload read as.
        /// </summary>
        [JsonPropertyName("decsace_rect"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? RectangularAttributeExtent { get; set; }

        /// <summary>DECLRMM (?69). Written only while set; absent means reset, which is what every legacy payload read as.</summary>
        [JsonPropertyName("declrmm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? LeftRightMarginMode { get; set; }
        [JsonPropertyName("allowColumnModeSwitch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AllowsColumnModeSwitch { get; set; }
        [JsonPropertyName("columnMode132"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Is132ColumnMode { get; set; }
    }

    /// <summary>Both kitty keyboard flag stacks and which one is live.</summary>
    public sealed class TerminalKittyKeyboardState
    {
        [JsonPropertyName("main")] public int[] MainStack { get; set; } = [];
        [JsonPropertyName("alt")] public int[] AltStack { get; set; } = [];
        [JsonPropertyName("alt_active")] public bool IsAltScreenActive { get; set; }
    }

    /// <summary>The grapheme-continuation state the write path consults for the next char.</summary>
    public sealed class TerminalGraphemeState
    {
        /// <summary>A lone high surrogate awaiting its pair, or null.</summary>
        [JsonPropertyName("hi")] public string? HighSurrogate { get; set; }

        [JsonPropertyName("col")] public int LastCharCol { get; set; } = -1;
        [JsonPropertyName("row")] public int LastCharRow { get; set; } = -1;
        [JsonPropertyName("zwj")] public bool IsAfterZwj { get; set; }
    }

    /// <summary>One sparse underline/overline decoration, as a <c>CellUnderline</c> holds it.</summary>
    public sealed class TerminalUnderlineEntry
    {
        [JsonPropertyName("s")] public byte Style { get; set; } = 1;
        [JsonPropertyName("ol"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Overline { get; set; }
        [JsonPropertyName("rgb")] public uint? Color { get; set; }
        [JsonPropertyName("idx")] public short ColorIndex { get; set; } = -1;
    }

    /// <summary>One OSC 8 link identity: the (URI, id) pair that defines it.</summary>
    public sealed class TerminalHyperlinkEntry
    {
        [JsonPropertyName("uri")] public string Uri { get; set; } = string.Empty;
        [JsonPropertyName("id")] public string? Id { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false, AllowDuplicateProperties = false)]
    [JsonSerializable(typeof(TerminalStateSnapshot))]
    public partial class TerminalStateJsonContext : JsonSerializerContext
    {
    }

    /// <summary>
    /// JSON envelope for <see cref="TerminalStateSnapshot"/>, with the cell blobs base64 inside -
    /// the same shape <see cref="ReplaySnapshot"/> uses, so one reader can handle both.
    /// </summary>
    /// <remarks>
    /// Source-generated rather than reflection-based because <c>Ntilde.App</c> publishes Native
    /// AOT with <c>IL2026</c> and <c>IL3050</c> as errors, and this type is reachable from there.
    /// </remarks>
    public static class TerminalStateSerializer
    {
        public static byte[] ToBytes(TerminalStateSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            return JsonSerializer.SerializeToUtf8Bytes(
                snapshot, TerminalStateJsonContext.Default.TerminalStateSnapshot);
        }

        public static TerminalStateSnapshot FromBytes(ReadOnlySpan<byte> bytes)
        {
            TerminalStateSnapshot? snapshot = JsonSerializer.Deserialize(
                bytes, TerminalStateJsonContext.Default.TerminalStateSnapshot);

            return snapshot ?? throw new InvalidOperationException(
                "Terminal state payload deserialized to null; the envelope is not a TerminalStateSnapshot.");
        }
    }
}
