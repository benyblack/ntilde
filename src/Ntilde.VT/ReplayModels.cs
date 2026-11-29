using System;
using System.Text.Json.Serialization;

namespace Ntilde.VT
{
    public class ReplayHeader
    {
        /// <summary>Header type written by current recorders.</summary>
        public const string TypeToken = "ntilderec";

        /// <summary>Header type written before the Ntilde rebrand. Accepted on read forever.</summary>
        public const string LegacyTypeToken = "novarec";

        public static bool IsKnownType(string? type)
            => type == TypeToken || type == LegacyTypeToken;

        public const int LegacyLayoutVersion = 2;
        public const int NativeSixelLayoutVersion = 3;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "";

        [JsonPropertyName("v")]
        public int Version { get; set; } = LegacyLayoutVersion;

        /// <summary>Required semantics, not an advertisement. Zero preserves historical header bytes.</summary>
        [JsonPropertyName("required_sixel_raster"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RequiredSixelRasterPolicy { get; set; }

        [JsonPropertyName("cols")]
        public int Cols { get; set; }

        [JsonPropertyName("rows")]
        public int Rows { get; set; }

        [JsonPropertyName("sixel_cw"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? SixelCellWidthPx { get; set; }
        [JsonPropertyName("sixel_ch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? SixelCellHeightPx { get; set; }

        [JsonPropertyName("date")]
        public string Date { get; set; } = DateTime.UtcNow.ToString("O");

        [JsonPropertyName("shell")]
        public string Shell { get; set; } = "";
    }

    public class ReplayEvent
    {
        [JsonPropertyName("t")]
        public long TimeOffsetMs { get; set; }

        [JsonPropertyName("type")]
        public string Type { get; set; } = "data";

        [JsonPropertyName("d")]
        public string? Data { get; set; }

        [JsonPropertyName("cols")]
        public int? Cols { get; set; }

        [JsonPropertyName("rows")]
        public int? Rows { get; set; }

        [JsonPropertyName("deccolm_allowed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ColumnModeInitiallyAllowed { get; set; }

        [JsonPropertyName("deccolm_csi_params"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ColumnModeCsiParameters { get; set; }

        [JsonPropertyName("n")]
        public string? MarkerName { get; set; }

        [JsonPropertyName("i")]
        public string? Input { get; set; }

        [JsonPropertyName("sixel_cw"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? SixelCellWidthPx { get; set; }
        [JsonPropertyName("sixel_ch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? SixelCellHeightPx { get; set; }

        [JsonPropertyName("s")]
        public ReplaySnapshot? Snapshot { get; set; }
    }

    public class ReplaySnapshot
    {
        [JsonPropertyName("text_sizing"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public System.Collections.Generic.List<TerminalTextSizingState>? TextSizing { get; set; }

        /// <summary>Complete terminal/parser cut, with no scrollback; legacy readers use the fields below.</summary>
        [JsonPropertyName("state"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TerminalStateSnapshot? State { get; set; }

        /// <summary>The checkpoint captured the decoder tail, including an explicitly empty tail.</summary>
        // Older recordings could serialize the uncaptured byte array as an empty base64 string.
        [JsonPropertyName("has_decoder_tail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool HasDecoderTail { get; set; }

        // A held prefix or explicit byte coding also identifies state captured by the byte decoder.
        [JsonIgnore]
        public bool HasCapturedDecoderTail =>
            State is { Version: TerminalStateSnapshot.CurrentVersion } state
            && (HasDecoderTail || state.DecoderTail is { Length: > 0 } || state.Parser is { OutputCoding: not 0 });

        [JsonPropertyName("cols")] public int Cols { get; set; }
        [JsonPropertyName("rows")] public int Rows { get; set; }
        [JsonPropertyName("cx")] public int CursorCol { get; set; }
        [JsonPropertyName("cy")] public int CursorRow { get; set; }
        [JsonPropertyName("alt")] public bool IsAltScreen { get; set; }
        [JsonPropertyName("st")] public int ScrollTop { get; set; }
        [JsonPropertyName("sb")] public int ScrollBottom { get; set; }

        [JsonPropertyName("awm")] public bool IsAutoWrapMode { get; set; }
        /// <summary>Reverse-wraparound (?45). Absent in older recordings, which reads as off.</summary>
        [JsonPropertyName("rwm")] public bool IsReverseWrapMode { get; set; }
        [JsonPropertyName("ckm")] public bool IsApplicationCursorKeys { get; set; }
        [JsonPropertyName("kap")] public bool IsApplicationKeypad { get; set; }
        [JsonPropertyName("m9")] public bool MouseModeX10PressOnly { get; set; }
        [JsonPropertyName("decom")] public bool IsOriginMode { get; set; }
        /// <summary>DECSCNM (?5). Absent (false) in legacy recordings.</summary>
        [JsonPropertyName("decscnm")] public bool IsReverseVideo { get; set; }
        /// <summary>DECSACE rectangle extent (Ps 2). Written only while selected; absent (false, the stream) in legacy recordings.</summary>
        [JsonPropertyName("decsace_rect"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsRectangularAttributeExtent { get; set; }
        [JsonPropertyName("sixel_display")] public bool IsSixelDisplayMode { get; set; }
        [JsonPropertyName("sixel_cw"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? SixelCellWidthPx { get; set; }
        [JsonPropertyName("sixel_ch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? SixelCellHeightPx { get; set; }
        [JsonPropertyName("bp")] public bool IsBracketedPasteMode { get; set; }
        [JsonPropertyName("mime_paste")] public bool IsClipboardPasteMode { get; set; }
        [JsonPropertyName("cv")] public bool IsCursorVisible { get; set; }

        /// <summary>
        /// Deferred autowrap state: the cursor sits on the last column with a
        /// wrap pending for the next printable character. Absent (false) in
        /// legacy recordings. Without this, a snapshot taken right after output
        /// fills the last column replays with the wrap dropped and the next
        /// character overwrites the row end instead of wrapping.
        /// </summary>
        [JsonPropertyName("pw")] public bool IsPendingWrap { get; set; }

        /// <summary>
        /// The visible rows' line attributes (DECDWL / DECDHL), one per row, 0 single width. Written only when a row
        /// is not single width; absent in legacy recordings, whose rows are single width.
        /// </summary>
        [JsonPropertyName("line_sizes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int[]? RowLineSizes { get; set; }

        [JsonPropertyName("fg")] public uint CurrentForeground { get; set; }
        [JsonPropertyName("bg")] public uint CurrentBackground { get; set; }
        [JsonPropertyName("fgi")] public short CurrentFgIndex { get; set; }
        [JsonPropertyName("bgi")] public short CurrentBgIndex { get; set; }
        [JsonPropertyName("dfg")] public bool IsDefaultForeground { get; set; }
        [JsonPropertyName("dbg")] public bool IsDefaultBackground { get; set; }
        [JsonPropertyName("inv")] public bool IsInverse { get; set; }
        [JsonPropertyName("bold")] public bool IsBold { get; set; }
        [JsonPropertyName("faint")] public bool IsFaint { get; set; }
        [JsonPropertyName("italic")] public bool IsItalic { get; set; }
        [JsonPropertyName("ul")] public bool IsUnderline { get; set; }
        [JsonPropertyName("ol"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsOverline { get; set; }
        [JsonPropertyName("dsca"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IsCharacterProtected { get; set; }
        [JsonPropertyName("blink")] public bool IsBlink { get; set; }
        [JsonPropertyName("strike")] public bool IsStrikethrough { get; set; }
        [JsonPropertyName("hidden")] public bool IsHidden { get; set; }

        /// <summary>The pen's underline style (#270); 1 (straight) in recordings made before it.</summary>
        [JsonPropertyName("uls")] public byte UnderlineStyle { get; set; } = 1;
        [JsonPropertyName("ulc")] public uint? UnderlineColor { get; set; }
        [JsonPropertyName("uli")] public short UnderlineColorIndex { get; set; } = -1;

        [JsonPropertyName("cells")]
        public string? CellsBase64 { get; set; }

        [JsonPropertyName("cells_sizeof")]
        public int? CellsSizeOf { get; set; }

        [JsonPropertyName("cells_layout_id")]
        public string? CellsLayoutId { get; set; }

        [JsonPropertyName("ext")]
        public System.Collections.Generic.Dictionary<int, string>? ExtendedText { get; set; }

        [JsonPropertyName("wrap")]
        public bool[]? RowWraps { get; set; }

        /// <summary>Content columns of soft-wrapped rows; -1 means legacy/full row.</summary>
        [JsonPropertyName("wrap_cols")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? RowWrapColumns { get; set; }

        /// <summary>Conservative authored extent per row; absent legacy data retains every column.</summary>
        [JsonPropertyName("written_cols")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? RowWrittenColumns { get; set; }

        /// <summary>Underline styles and colors (#270) keyed by <c>row * cols + col</c>; absent when none.</summary>
        [JsonPropertyName("ul_cells")]
        public System.Collections.Generic.Dictionary<int, TerminalUnderlineEntry>? Underlines { get; set; }

        /// <summary>DECSCA-protected cells as <c>row * cols + col</c> keys; absent when none.</summary>
        [JsonPropertyName("prot_cells")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int[]? ProtectedCells { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false, AllowDuplicateProperties = false)]
    [JsonSerializable(typeof(ReplayHeader))]
    [JsonSerializable(typeof(ReplayEvent))]
    [JsonSerializable(typeof(ReplaySnapshot))]
    public partial class ReplayJsonContext : JsonSerializerContext
    {
    }
}
