using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Ntilde.VT.Storage;

namespace Ntilde.VT
{
    public partial class TerminalBuffer
    {
        private static (int Row, int Column) MapReflowOffset(List<int>? rowStarts, int offset, int columns, bool keepInFlow)
        {
            ArgumentNullException.ThrowIfNull(rowStarts);
            int row = rowStarts.BinarySearch(offset);
            if (row < 0) row = Math.Max(0, ~row - 1);
            int column = offset - rowStarts[row];
            int targetRow = row + column / columns;
            return keepInFlow && targetRow >= rowStarts.Count
                ? (rowStarts.Count - 1, columns - 1)
                : (targetRow, column % columns);
        }

        private static (int Row, int Column) MapPromptEndOffset(List<int> rowStarts, int offset)
        {
            if (offset == 0) return (0, 0);
            int previousCellRow = rowStarts.BinarySearch(offset - 1);
            if (previousCellRow < 0) previousCellRow = ~previousCellRow - 1;
            return (previousCellRow, offset - rowStarts[previousCellRow]);
        }

        private sealed class ReflowPromptAnchor(ShellIntegrationMark mark, bool isEnd = false, bool hasWrittenText = false)
        {
            public ShellIntegrationMark Mark { get; } = mark;
            public bool IsEnd { get; } = isEnd;
            public bool HasWrittenText { get; } = hasWrittenText;
            public (int Row, int Column) Placement { get; set; } = (-1, -1);
        }

        private sealed class ReflowEngineContext
        {
            private readonly SavedCursorStates _savedCursors;
            private TerminalRow[] _viewport;
            private ScrollbackPages _scrollback;
            private readonly List<TerminalImage> _images;
            // Pruned images retire their handles through the owning buffer's queue; the
            // reflow works on a copy of the list reference, so it needs the buffer back-reference.
            private readonly TerminalBuffer _source;
            private readonly bool _isAltScreen;
            private readonly TerminalTheme Theme;
            private readonly long _maxScrollbackBytes;
            private int _cursorRow;
            private int _cursorCol;
            // The cursor stood after the last character of a double-size line and the re-wrap filled that row: it
            // waits at the row's last column with a wrap pending, as it would after writing that character.
            private bool _cursorWaitsAtDoubleRowEnd;
            // The cursor was on a double-size line, so the re-wrap decides its pending wrap afresh: a wrap pending at
            // the old last column means "after that character", which is an ordinary column once the row is wider.
            // A wrap that was pending stays pending at a filled row's end whatever DECAWM says now; a new one needs DECAWM.
            private bool _cursorOnDoubleLine;
            // The character a combining mark would attach to, when it was on a double-size line: where it is now
            // (a viewport row, or column -1 once it has left the screen).
            private bool _lastCharOnDoubleLine;
            private readonly int _oldCursorRow;
            private readonly int _oldCursorCol;
            private int _lastCharRow;
            private int _lastCharCol = -1;
            private readonly bool _cursorPendingWrap;
            private readonly Func<string, int> _getGraphemeWidth;

            // Shell-integration marks carried across the reflow. See TerminalBuffer's
            // CommandStartMark for why they live on the buffer at all. Each is remapped by
            // logical-line index + offset-in-logical-line, exactly like the cursor and the
            // saved cursors, and cleared when it cannot be placed.
            private ShellIntegrationMark? _commandStartMark;
            private ShellIntegrationMark? _commandOutputStartMark;

            // The values read at construction, kept so Apply can compare-and-swap. The parser
            // runs on the PTY thread and can land a fresh OSC 133;B while the reflow is working;
            // writing the re-anchored old mark over it would leave the readers pointing at the
            // previous prompt with perfectly valid-looking coordinates, which is worse than the
            // bug being fixed. If the slot moved under us, the newer mark wins untouched.
            private readonly ShellIntegrationMark? _observedCommandStartMark;
            private readonly ShellIntegrationMark? _observedCommandOutputStartMark;
            private readonly ulong _promptVersion;
            private readonly ReflowPromptAnchor[]? _promptAnchors;
            private ShellIntegrationMark? _reflowedPrimaryPrompt;
            private ShellIntegrationMark? _reflowedPromptEnd;
            private List<SecondaryClickPrompt>? _reflowedSecondaryPrompts;

            public ReflowEngineContext(TerminalBuffer source)
            {
                _savedCursors = source._savedCursors;
                _viewport = source._viewport;
                _scrollback = source._scrollback;
                _commandStartMark = _observedCommandStartMark = source.CommandStartMark;
                _commandOutputStartMark = _observedCommandOutputStartMark = source.CommandOutputStartMark;
                if (source.CaptureClickPromptForReflow() is { } prompt)
                {
                    _promptVersion = prompt.Version;
                    _promptAnchors = prompt.Secondary.Select(anchor => new ReflowPromptAnchor(anchor.Mark, hasWrittenText: anchor.HasWrittenText))
                        .Prepend(new ReflowPromptAnchor(prompt.End, isEnd: true))
                        .Prepend(new ReflowPromptAnchor(prompt.Primary)).ToArray();
                }
                _maxScrollbackBytes = source.MaxScrollbackBytes;
                _images = source._images;
                _source = source;
                _isAltScreen = source._isAltScreen;
                Theme = source.Theme;
                // The reflow rebuilds the main screen. While the alternate screen is showing, the main screen's
                // cursor is the one kept aside for the way back, not the live one.
                var mainCursor = source._screenCursorStates.Main;
                _cursorRow = _isAltScreen ? Math.Clamp(mainCursor.Row, 0, Math.Max(0, _viewport.Length - 1)) : source._cursorRow;
                _cursorCol = _isAltScreen ? Math.Max(0, mainCursor.Col) : source._cursorCol;
                _cursorPendingWrap = _isAltScreen ? mainCursor.IsPendingWrap : source._isPendingWrap;
                _oldCursorRow = _cursorRow;
                _oldCursorCol = _cursorCol;
                // Lambda, not a method group: GetGraphemeWidth takes a span now (#165) and does not
                // match Func<string, int> directly. The reflow engine works in strings throughout.
                _getGraphemeWidth = text => source.GetGraphemeWidth(text);
            }

            public void Execute(int oldCols, int oldRows, int newCols, int newRows)
            {
                Reflow(oldCols, oldRows, newCols, newRows);
            }

            public void Apply(TerminalBuffer target)
            {
                target._viewport = _viewport;
                target._scrollback = _scrollback;
                bool pendingWrapAtRowEnd = _cursorWaitsAtDoubleRowEnd && (_cursorPendingWrap || target.Modes.IsAutoWrapMode);
                if (_isAltScreen)
                {
                    var mainCursor = target._screenCursorStates.Main;
                    mainCursor.Row = _cursorRow;
                    mainCursor.Col = _cursorCol;
                    if (_cursorOnDoubleLine) mainCursor.IsPendingWrap = pendingWrapAtRowEnd;
                }
                else
                {
                    target._cursorRow = _cursorRow;
                    target._cursorCol = _cursorCol;
                    if (_cursorOnDoubleLine) target._isPendingWrap = pendingWrapAtRowEnd;
                }
                if (_lastCharOnDoubleLine)
                {
                    target._lastCharRow = _lastCharRow;
                    target._lastCharCol = _lastCharCol;
                }
                else if (!_isAltScreen && target._lastCharCol >= 0 && target._lastCharRow == _oldCursorRow && _cursorRow != _oldCursorRow)
                {
                    // The cursor's row moved (a line above it re-wrapped into more or fewer rows) and the character
                    // just written moved with it: it is still as far left of the cursor as it was.
                    int col = _cursorCol - (_oldCursorCol - target._lastCharCol);
                    target._lastCharRow = _cursorRow;
                    target._lastCharCol = col >= 0 && col <= _cursorCol ? col : -1;
                }
                if (target.CommandStartMark == _observedCommandStartMark)
                {
                    target.CommandStartMark = _commandStartMark;
                }

                if (target.CommandOutputStartMark == _observedCommandOutputStartMark)
                {
                    target.CommandOutputStartMark = _commandOutputStartMark;
                }
                if (_reflowedSecondaryPrompts != null)
                {
                    target.RestoreClickPromptAfterReflow(_promptVersion, _reflowedPrimaryPrompt, _reflowedPromptEnd, _reflowedSecondaryPrompts);
                }
            }

            /// <summary>
            /// Physical row index (scrollback rows + viewport row) a tracked mark currently
            /// names, or <c>-1</c> when the mark is not a live main-screen mark.
            /// </summary>
            /// <remarks>
            /// <c>AbsoluteRow - TotalRowsEvicted</c> rather than <c>Row</c>: eviction may have
            /// shifted the row since capture, and the absolute form is the one that survives it.
            /// An alt-screen mark shares no numbering with the main screen the reflow rebuilds,
            /// and a mark from another epoch is already meaningless, so both are refused here
            /// rather than mapped to a plausible wrong row.
            /// </remarks>
            private int GetTrackedMarkPhysicalRow(ShellIntegrationMark? mark)
            {
                // Not gated on _isAltScreen: the reflow rebuilds the *main* screen even when the
                // alt screen is the one on display (Resize swaps it in), and a main-screen mark
                // names main-screen content either way.
                if (mark is not ShellIntegrationMark live || live.IsAltScreen)
                {
                    return -1;
                }

                if (live.Generation != _scrollback.Generation)
                {
                    return -1;
                }

                long derived = live.AbsoluteRow - _scrollback.TotalRowsEvicted;
                if (derived < 0 || derived > int.MaxValue)
                {
                    return -1;
                }

                return (int)derived;
            }

            /// <summary>
            /// Rebuilds a tracked mark from the row/column the reflow placed it at, or returns
            /// <see langword="null"/> when it could not be placed.
            /// </summary>
            /// <param name="newPhysRow">Index into the reflowed row list, or <c>-1</c>.</param>
            /// <param name="newPhysCol">Column within that row.</param>
            /// <param name="discardedRows">
            /// Rows the rebuilt scrollback evicted while being refilled. Subtracting it converts
            /// a reflowed-row index into the buffer's current addressing space, which is the same
            /// conversion the image re-anchoring below performs.
            /// </param>
            private ShellIntegrationMark? RebuildTrackedMark(
                ShellIntegrationMark? original, int newPhysRow, int newPhysCol, int discardedRows, int newCols, bool allowEndColumn = false)
            {
                if (original is not ShellIntegrationMark live || newPhysRow < 0)
                {
                    return null;
                }

                int row = newPhysRow - discardedRows;
                if (row < 0)
                {
                    return null; // the marked line was discarded while the scrollback was rebuilt
                }

                // A mark parked one past the last column has no cell to name once the row is
                // re-wrapped; refusing is the same answer the readers would give.
                if (newPhysCol < 0 || newPhysCol > (allowEndColumn ? newCols : newCols - 1))
                {
                    return null;
                }

                return live with
                {
                    Row = row,
                    Column = newPhysCol,
                    // TotalRowsEvicted of the rebuilt store is exactly discardedRows, so
                    // AbsoluteRow = discardedRows + row collapses to the reflowed index.
                    AbsoluteRow = newPhysRow,
                    Generation = _scrollback.Generation,
                };
            }

            private TerminalRow ResizeSizedPhysicalRow(TerminalRow source, int cols, int rows)
            {
                var result = new TerminalRow(cols, Theme.Foreground, Theme.Background);
                Array.Copy(source.Cells, result.Cells, Math.Min(cols, source.Cells.Length));
                result.CopyRowMetadataFrom(source, cols);
                for (int col = 0; col < Math.Min(cols, source.Cells.Length); col++)
                {
                    var piece = source.GetTextSizing(col);
                    if (piece == null) continue;
                    int left = col - piece.ColumnOffset;
                    if (left + piece.Block.Width <= cols && piece.Block.Height <= rows) continue;
                    result.Cells[col] = TerminalCell.Default;
                    result.SetExtendedText(col, null);
                    result.SetHyperlink(col, null);
                    result.SetUnderline(col, null);
                    result.SetProtected(col, false);
                    result.SetTextSizing(col, null);
                }
                if (cols > 0 && result.Cells[cols - 1].IsWide)
                {
                    result.Cells[cols - 1] = TerminalCell.Default;
                    result.SetExtendedText(cols - 1, null);
                    result.SetProtected(cols - 1, false);
                }
                result.WrittenColumns = Math.Min(cols, source.WrittenColumns);
                result.IsWrapped = false;
                result.LineSize = source.LineSize;
                return result;
            }

            private int GetGraphemeWidth(string textElement)
            {
                return _getGraphemeWidth(textElement);
            }

            // Streams the reflow one logical line at a time. It used to materialise the whole
            // scrollback four times over - a TerminalRow copy of every old row, one (cell, grapheme,
            // link) entry per cell in a pooled scratch array sized rows x the wider width (rounded up
            // to a power of two by the pool, and retained by it afterwards), a TerminalRow per
            // re-wrapped row, and the rebuilt pages: about 1 GB per pane at 100k lines. Now old
            // scrollback rows are read in place through one reused row, only the logical line being
            // assembled is buffered, and re-wrapped history rows go straight into the new pages
            // through one reused row. Only lines that start in the old viewport - at most a screen's
            // worth - become TerminalRow objects, because they may become the new viewport.
            private void Reflow(int oldCols, int oldRows, int newCols, int newRows)
            {
                try
                {
                    if (newCols <= 0 || newRows <= 0) return;

                    int oldScrollbackCount = _scrollback.Count;

                    // 1. Capture Cursor Content Pre-Resize
                    int absCursorPhysicalIdx = oldScrollbackCount + _cursorRow;
                    int cursorLogicalIdx = -1;
                    int cursorInLogicalOffset = -1;

                    int absMainSavedIdx = oldScrollbackCount + _savedCursors.Main.Row;
                    int mainSavedLogicalIdx = -1;
                    int mainSavedInLogicalOffset = -1;

                    int absAltSavedIdx = oldScrollbackCount + _savedCursors.Alt.Row;
                    int altSavedLogicalIdx = -1;
                    int altSavedInLogicalOffset = -1;

                    // Shell-integration marks ride through on the same (logical line, offset)
                    // identity the cursors use. -1 means "not a live main-screen mark", which
                    // short-circuits every tracking branch below and leaves the slot cleared.
                    int absCommandStartIdx = GetTrackedMarkPhysicalRow(_commandStartMark);
                    int commandStartLogicalIdx = -1;
                    int commandStartInLogicalOffset = -1;

                    int absOutputStartIdx = GetTrackedMarkPhysicalRow(_commandOutputStartMark);
                    int outputStartLogicalIdx = -1;
                    int outputStartInLogicalOffset = -1;

                    // 2. Physical Extraction with Padding Trim

                    // Calculate how many viewport rows have content
                    int lastActiveVpRow = -1;
                    int actualVpLen = _viewport.Length;
                    for (int i = 0; i < Math.Min(oldRows, actualVpLen); i++)
                    {
                        var row = _viewport[i];
                        bool isEmpty = true;
                        foreach (var cell in row.Cells)
                        {
                            if (cell.Character != ' ' && cell.Character != '\0' || !cell.IsDefaultBackground)
                            {
                                isEmpty = false;
                                break;
                            }
                        }
                        if (!isEmpty || row.LineSize != LineSize.SingleWidth || row.GetTextSizingMap() is { Count: > 0 } || row.GetUnderlineMap() is { Count: > 0 } || row.HasProtectedCells || i <= _cursorRow || i == _savedCursors.Main.Row || i == _savedCursors.Alt.Row) lastActiveVpRow = i;
                    }

                    int vpRowsToTake = Math.Max(lastActiveVpRow + 1,
                        _source.NativeSixelViewportRowsToFlow(oldScrollbackCount, Math.Min(oldRows, actualVpLen)));
                    int totalPhysRows = oldScrollbackCount + vpRowsToTake;
                    bool promptEndTrimmed = _promptAnchors != null
                        && GetTrackedMarkPhysicalRow(_promptAnchors[1].Mark) >= totalPhysRows;
                    (int Row, int Column) lastFlowedText = (-1, -1);

                    // Logical lines that start before this physical row are history: every row they
                    // flow into stays in the scrollback. Lines from here on are the old viewport's.
                    int splitPhysIndex = oldScrollbackCount;

                    // Image anchoring has always let the last logical line run to the end of the
                    // TerminalRow[] the previous implementation rented for the physical rows - the
                    // pool's bucket size, the next power of two that is at least 16 - so an image
                    // parked below the content anchored to that line only within that range and
                    // otherwise kept its coordinates. Reproduced exactly: which stray images move
                    // is a behaviour question, not part of making the reflow stream.
                    int lastLineEnd = totalPhysRows == 0
                        ? 0
                        : (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(totalPhysRows, 16));

                    // 3. Metadata-Aware Logical Reconstruction
                    // The hyperlink travels alongside the extended grapheme, not separately: both are
                    // column-keyed side tables, and reflow re-columns everything (#164 item 2a).
                    var line = new (TerminalCell Cell, string? ExtendedText, Links.Hyperlink? Hyperlink, CellUnderline? Underline, bool Protected)[Math.Max(oldCols, newCols) * 2 + 16];
                    int lineLen = 0;
                    int lineStartPhys = -1;
                    int logicalIdx = 0;

                    // Main-screen images still to be anchored, and where the flow puts each one.
                    // Alt-screen images use viewport-relative CellY and must not be anchored to (and
                    // repositioned by) main logical lines.
                    var unanchoredImages = new List<TerminalImage>();
                    foreach (var img in _images)
                    {
                        if (img != null && !img.IsAltScreenImage) unanchoredImages.Add(img);
                    }
                    var imagePlacements = new List<(TerminalImage Image, int NewY, int NewX)>();
                    // Wide pre-wrap gaps do not contribute to the logical stream on either side of
                    // the reflow. Image and prompt anchors use its actual row boundaries.
                    var sourceRowOffsets = unanchoredImages.Count > 0 ? new List<int>() : null;
                    var targetRowOffsets = unanchoredImages.Count > 0 || _promptAnchors != null ? new List<int>() : null;
                    var promptAnchorsByRow = _promptAnchors?.GroupBy(anchor => GetTrackedMarkPhysicalRow(anchor.Mark))
                        .ToDictionary(group => group.Key, group => group.ToArray());
                    var linePromptAnchors = _promptAnchors == null ? null : new List<(ReflowPromptAnchor Anchor, int Offset)>();
                    var linePromptText = _promptAnchors == null ? null : new PromptTextReflow();
                    var lineAnchors = new List<(TerminalImage Image, int OffsetInLogicalLine)>();

                    // 5. Distribution state
                    var newScrollback = new ScrollbackPages(newCols, _sharedPagePool, _maxScrollbackBytes)
                    {
                        FirstBidiPrefix = _scrollback.FirstBidiPrefix,
                        FirstBidiPrefixLineSize = _scrollback.FirstBidiPrefixLineSize,
                    };
                    var activeRows = new List<TerminalRow>();
                    var historyRow = new TerminalRow(newCols, Theme.Foreground, Theme.Background);
                    var scrollbackRow = new TerminalRow(oldCols, Theme.Foreground, Theme.Background);
                    var def = new TerminalCell(' ', Theme.Foreground, Theme.Background, false, false, true, true);
                    int flowedRows = 0;
                    int historyRowCount = 0; // Tracks physical rows generated from original history

                    int newCursorPhysRow = -1;
                    int newCursorPhysCol = -1;
                    int newMainSavedPhysRow = -1;
                    int newMainSavedPhysCol = -1;
                    int newAltSavedPhysRow = -1;
                    int newAltSavedPhysCol = -1;
                    int newCommandStartPhysRow = -1;
                    int newCommandStartPhysCol = -1;
                    int newOutputStartPhysRow = -1;
                    int newOutputStartPhysCol = -1;

                    void EnsureLineCapacity(int needed)
                    {
                        if (needed <= line.Length) return;
                        Array.Resize(ref line, Math.Max(needed, line.Length * 2));
                    }

                    // A flowed row of a history line goes straight into the new pages; the pages
                    // keep the side-table maps by reference, so the reused row gets fresh ones.
                    void EmitRow(TerminalRow row, bool isHistory)
                    {
                        if (promptEndTrimmed && row.PromptTextColumns > 0)
                            lastFlowedText = (flowedRows, row.PromptTextColumns);
                        if (isHistory)
                        {
                            newScrollback.AppendRow(row);
                            row.ClearExtendedText();
                            row.ClearHyperlinks();
                            row.ClearUnderlines();
                            row.ClearProtection();
                            row.ClearTextSizing();
                            row.IsWrapped = false;
                            row.LineSize = LineSize.SingleWidth;
                        }
                        else
                        {
                            activeRows.Add(row);
                        }
                        flowedRows++;
                    }

                    // Re-wraps the logical line assembled in `line` at newCols. endPhysExclusive is
                    // where the next line starts; the last line extends to the end of the buffer.
                    void FlowLine(int i, int lineCount, int startPhys, int endPhysExclusive)
                    {
                        bool isHistory = startPhys < splitPhysIndex;
                        int startFlowIndex = flowedRows;

                        // 5b. Anchor Images to Logical Positions
                        lineAnchors.Clear();
                        targetRowOffsets?.Clear();
                        for (int k = unanchoredImages.Count - 1; k >= 0; k--)
                        {
                            var img = unanchoredImages[k];
                            if (img.CellY >= startPhys && img.CellY < endPhysExclusive)
                            {
                                int rowOffset = img.CellY - startPhys;
                                int rowStart = sourceRowOffsets != null && rowOffset < sourceRowOffsets.Count
                                    ? sourceRowOffsets[rowOffset] : rowOffset * oldCols;
                                lineAnchors.Add((img, rowStart + img.CellX));
                                unanchoredImages.RemoveAt(k);
                            }
                        }

                        if (lineCount == 0)
                        {
                            targetRowOffsets?.Add(0);
                            // If this is the WIPED prompt, place cursor here
                            if (i == cursorLogicalIdx) { newCursorPhysRow = flowedRows; newCursorPhysCol = 0; }
                            if (i == mainSavedLogicalIdx) { newMainSavedPhysRow = flowedRows; newMainSavedPhysCol = 0; }
                            if (i == altSavedLogicalIdx) { newAltSavedPhysRow = flowedRows; newAltSavedPhysCol = 0; }
                            if (i == commandStartLogicalIdx) { newCommandStartPhysRow = flowedRows; newCommandStartPhysCol = 0; }
                            if (i == outputStartLogicalIdx) { newOutputStartPhysRow = flowedRows; newOutputStartPhysCol = 0; }
                            if (isHistory)
                            {
                                historyRow.WrittenColumns = 0;
                                for (int c = 0; c < newCols; c++) historyRow.Cells[c] = def;
                                EmitRow(historyRow, isHistory: true);
                            }
                            else
                            {
                                EmitRow(new TerminalRow(newCols, Theme.Foreground, Theme.Background), isHistory: false);
                            }
                        }
                        else
                        {
                            int processed = 0;
                            while (processed < lineCount)
                            {
                                targetRowOffsets?.Add(processed);
                                int remaining = lineCount - processed;
                                int take = Math.Min(remaining, newCols);

                                // Prevent splitting a wide character across lines
                                if (take < remaining && take > 0 && line[processed + take - 1].Cell.IsWide)
                                {
                                    take--; // This row will end with a space, wide char moves to next row
                                }

                                // If take is 0 but we have remaining (newCols is 1 and we have a wide char),
                                // we're forced to just take it and let it be clipped, otherwise infinite loop.
                                if (take == 0 && remaining > 0) take = 1;

                                // Mapping
                                if (i == cursorLogicalIdx)
                                {
                                    if (cursorInLogicalOffset >= processed && cursorInLogicalOffset < processed + newCols)
                                    {
                                        newCursorPhysRow = flowedRows;
                                        newCursorPhysCol = cursorInLogicalOffset - processed;
                                    }
                                    else if (cursorInLogicalOffset == processed + newCols && remaining == newCols)
                                    {
                                        newCursorPhysRow = flowedRows;
                                        newCursorPhysCol = newCols;
                                    }
                                }

                                if (i == mainSavedLogicalIdx)
                                {
                                    if (mainSavedInLogicalOffset >= processed && mainSavedInLogicalOffset < processed + newCols)
                                    {
                                        newMainSavedPhysRow = flowedRows;
                                        newMainSavedPhysCol = mainSavedInLogicalOffset - processed;
                                    }
                                }

                                if (i == altSavedLogicalIdx)
                                {
                                    if (altSavedInLogicalOffset >= processed && altSavedInLogicalOffset < processed + newCols)
                                    {
                                        newAltSavedPhysRow = flowedRows;
                                        newAltSavedPhysCol = altSavedInLogicalOffset - processed;
                                    }
                                }

                                if (i == commandStartLogicalIdx)
                                {
                                    if (commandStartInLogicalOffset >= processed && commandStartInLogicalOffset < processed + newCols)
                                    {
                                        newCommandStartPhysRow = flowedRows;
                                        newCommandStartPhysCol = commandStartInLogicalOffset - processed;
                                    }
                                }

                                if (i == outputStartLogicalIdx)
                                {
                                    if (outputStartInLogicalOffset >= processed && outputStartInLogicalOffset < processed + newCols)
                                    {
                                        newOutputStartPhysRow = flowedRows;
                                        newOutputStartPhysCol = outputStartInLogicalOffset - processed;
                                    }
                                }

                                var row = isHistory ? historyRow : new TerminalRow(newCols, Theme.Foreground, Theme.Background);
                                for (int c = 0; c < take; c++)
                                {
                                    var entry = line[processed + c];
                                    row.Cells[c] = entry.Cell;
                                    row.SetExtendedText(c, entry.ExtendedText);
                                    row.SetHyperlink(c, entry.Hyperlink);
                                    row.SetUnderline(c, entry.Underline);
                                    row.SetProtected(c, entry.Protected);
                                }

                                // Style-Aware Padding
                                // We use TRUE default style for padding, NOT the last character's style.
                                // This prevents "Background Leakage" (e.g. blue/green bars) when resizing.
                                for (int c = take; c < newCols; c++) row.Cells[c] = def;

                                row.WrittenColumns = take;
                                row.PromptTextSpans = linePromptText?.ReadRow(processed, take);
                                row.IsWrapped = remaining > newCols;
                                row.WrappedColumns = row.IsWrapped ? take : null;
                                EmitRow(row, isHistory);
                                processed += take;
                            }
                        }

                        // If this line belongs to history (before viewport start), add its generated rows to count
                        if (isHistory)
                        {
                            historyRowCount += flowedRows - startFlowIndex;
                        }

                        foreach (var (image, offsetInLine) in lineAnchors)
                        {
                            var position = MapReflowOffset(targetRowOffsets, offsetInLine, newCols,
                                keepInFlow: image.NativeRaster is not null);
                            imagePlacements.Add((image, startFlowIndex + position.Row, position.Column));
                        }

                        linePromptText?.Clear();
                        if (linePromptAnchors == null) return;
                        foreach (var (anchor, offset) in linePromptAnchors)
                        {
                            // Prompt metadata follows the retained text. It cannot add padding or
                            // change content when the same grid is reflowed after snapshot import.
                            int retainedOffset = Math.Min(offset, lineCount);
                            var position = anchor.IsEnd
                                ? MapPromptEndOffset(targetRowOffsets!, retainedOffset)
                                : MapReflowOffset(targetRowOffsets, retainedOffset, newCols, keepInFlow: true);
                            anchor.Placement = (startFlowIndex + position.Row, position.Column);
                        }
                        linePromptAnchors.Clear();
                    }

                    // Old scrollback rows already handed back to the pool; the store's logical indexes
                    // shift down by this much as its oldest pages go.
                    int oldRowsReleased = 0;

                    // A double-size line (DECDWL / DECDHL) holds half the page's columns, so it re-wraps at half the
                    // new width into rows that keep its attribute, and rejoins when the page widens again. The two
                    // halves of a double-height line re-wrap side by side and are laid out top, bottom, top, bottom,
                    // so every top half stays directly above its bottom half.
                    var doubleStreams = new[] { new List<(TerminalCell Cell, string? ExtendedText, Links.Hyperlink? Hyperlink, CellUnderline? Underline, bool Protected)>(), new List<(TerminalCell Cell, string? ExtendedText, Links.Hyperlink? Hyperlink, CellUnderline? Underline, bool Protected)>() };
                    // Where each line of text starts in a stream: one line, unless a row in it started a new one.
                    var doubleSegments = new[] { new List<int>(), new List<int>() };
                    // Soft: the text carries on in the stream's next chunk.
                    var doubleChunks = new[] { new List<(int Segment, int Start, int Take, bool Soft)>(), new List<(int Segment, int Start, int Take, bool Soft)>() };
                    // What sits on the line and has to be found again: 0 cursor, 1 the main saved cursor, 3 and 4 the shell marks,
                    // 5 an image, 6 the character a combining mark attaches to.
                    int newLastCharPhysRow = -1;
                    int newLastCharPhysCol = -1;
                    var doubleTracked = new List<(int Kind, int Stream, int Segment, int Offset, TerminalImage? Image)>();
                    var doublePromptAnchors = _promptAnchors == null
                        ? null : new List<(ReflowPromptAnchor Anchor, int Stream, int Segment, int Offset)>();
                    var doublePromptText = _promptAnchors == null ? null : new[] { new PromptTextReflow(), new PromptTextReflow() };
                    int doubleStartPhys = -1;
                    var doubleLine = default(DoubleSizeLineRows);
                    // How many of the line's rows were history.
                    int doubleHistoryRows = 0;
                    bool mainSavedOnDoubleLine = false, mainSavedWaitsAtDoubleRowEnd = false;

                    // Whether the next physical row carries on the double-size line being assembled, and in which
                    // half: -1 when it starts a line of its own. A row continues the row before it only through a
                    // soft wrap; the bottom half of a double-height line is the row straight after its top half.
                    LineSize LineSizeAtPhys(int phys, int released)
                    {
                        if (phys >= totalPhysRows) return LineSize.SingleWidth;
                        if (phys < oldScrollbackCount) return _scrollback.GetLineSize(phys - released);
                        int vpRow = phys - oldScrollbackCount;
                        return vpRow < actualVpLen ? _viewport[vpRow].LineSize : LineSize.SingleWidth;
                    }

                    // Where a cursor stands in its row's text. A wrap pending on its column puts it after that column's character.
                    static int DoubleLineOffset(int col, bool pendingWrap, int lastCol) => Math.Min(col, lastCol) + (pendingWrap ? 1 : 0);

                    void AddDoubleRow(TerminalRow row, int phys, int stream, bool startsNewLine)
                    {
                        var target = doubleStreams[stream];
                        int start = target.Count;
                        if (doubleSegments[stream].Count == 0 || startsNewLine) doubleSegments[stream].Add(start);
                        int segment = doubleSegments[stream].Count - 1;
                        int lastCol = Math.Max(1, oldCols / 2) - 1;
                        // Only the left half is the line. What an erase with a background colour painted past it was never shown.
                        int shown = Math.Min(lastCol + 1, row.Cells.Length);
                        var promptAnchors = promptAnchorsByRow?.GetValueOrDefault(phys);
                        int len;
                        if (row.IsWrapped)
                        {
                            len = Math.Clamp(row.WrappedColumns ?? shown, 0, shown);
                        }
                        else
                        {
                            len = 0;
                            for (int scan = 0; scan < row.Cells.Length; scan++)
                            {
                                var cell = row.Cells[scan];
                                bool text = (cell.Character != ' ' && cell.Character != '\0') || cell.HasExtendedText || cell.IsWideContinuation;
                                // Past the half only text counts: a row resized before double-size lines re-wrapped
                                // can still hold some there, while a background or a style there was never shown.
                                if (text || (scan < shown && (!cell.IsDefaultBackground || cell.IsUnderline || cell.IsInverse || cell.IsStrikethrough
                                    || row.GetHyperlink(scan) != null || row.GetUnderline(scan) != null || row.IsProtected(scan))))
                                {
                                    len = scan + 1;
                                }
                            }
                            // Typed spaces at the end are text: the row's authored extent says how far they go.
                            len = Math.Max(len, Math.Min(row.WrittenColumns, shown));
                            // Blank cells up to the cursor, a saved cursor or a shell mark are kept, so each stays on its column.
                            if (phys == absCursorPhysicalIdx) len = Math.Max(len, DoubleLineOffset(_cursorCol, _cursorPendingWrap, lastCol));
                            if (phys == absMainSavedIdx) len = Math.Max(len, DoubleLineOffset(_savedCursors.Main.Col, _savedCursors.Main.IsPendingWrap, lastCol));
                            if (phys == absCommandStartIdx && _commandStartMark is ShellIntegrationMark csPad) len = Math.Max(len, Math.Min(csPad.Column, lastCol + 1));
                            if (phys == absOutputStartIdx && _commandOutputStartMark is ShellIntegrationMark osPad) len = Math.Max(len, Math.Min(osPad.Column, lastCol + 1));
                            foreach (var image in unanchoredImages)
                                if (image.CellY == phys) len = Math.Max(len, Math.Clamp(image.CellX, 0, lastCol));
                            len = Math.Min(len, row.Cells.Length);
                        }

                        if (phys == absCursorPhysicalIdx) doubleTracked.Add((0, stream, segment, start + Math.Min(DoubleLineOffset(_cursorCol, _cursorPendingWrap, lastCol), len), null));
                        if (phys == absMainSavedIdx) doubleTracked.Add((1, stream, segment, start + Math.Min(DoubleLineOffset(_savedCursors.Main.Col, _savedCursors.Main.IsPendingWrap, lastCol), len), null));
                        // The alternate screen's saved cursor names a place on that screen, not in this text: it stays as it is.
                        if (!_isAltScreen && _source._lastCharCol >= 0 && phys == oldScrollbackCount + _source._lastCharRow)
                            doubleTracked.Add((6, stream, segment, start + Math.Min(_source._lastCharCol, Math.Max(0, len - 1)), null));
                        if (phys < splitPhysIndex) doubleHistoryRows++;
                        if (phys == absCommandStartIdx && _commandStartMark is ShellIntegrationMark cs) doubleTracked.Add((3, stream, segment, start + Math.Min(cs.Column, len), null));
                        if (phys == absOutputStartIdx && _commandOutputStartMark is ShellIntegrationMark os) doubleTracked.Add((4, stream, segment, start + Math.Min(os.Column, len), null));
                        if (promptAnchors != null)
                            foreach (var anchor in promptAnchors)
                                doublePromptAnchors!.Add((anchor, stream, segment, start + Math.Min(anchor.Mark.Column, len)));
                        for (int k = unanchoredImages.Count - 1; k >= 0; k--)
                        {
                            if (unanchoredImages[k].CellY != phys) continue;
                            doubleTracked.Add((5, stream, segment, start + Math.Clamp(unanchoredImages[k].CellX, 0, len), unanchoredImages[k]));
                            unanchoredImages.RemoveAt(k);
                        }

                        doublePromptText?[stream].Append(row, start, 0, len);
                        for (int k = 0; k < len; k++)
                            target.Add((row.Cells[k], row.GetExtendedText(k), row.GetHyperlink(k), row.GetUnderline(k), row.IsProtected(k)));

                    }

                    void EmitDoubleRow(int stream, int chunk, LineSize size, bool lastRowOfHalf, bool isHistory)
                    {
                        var chunks = doubleChunks[stream];
                        var (_, start, take, soft) = chunk < chunks.Count ? chunks[chunk] : (0, 0, 0, false);
                        // The last chunk of the stream carries on into the blank rows that keep it level with a
                        // longer other half, so a wider page takes them back. A line that ends inside the stream does not.
                        bool wrapped = chunk + 1 < chunks.Count ? soft : !lastRowOfHalf;
                        var source = doubleStreams[stream];
                        var row = isHistory ? historyRow : new TerminalRow(newCols, Theme.Foreground, Theme.Background);
                        for (int c = 0; c < take; c++)
                        {
                            var entry = source[start + c];
                            row.Cells[c] = entry.Cell;
                            row.SetExtendedText(c, entry.ExtendedText);
                            row.SetHyperlink(c, entry.Hyperlink);
                            row.SetUnderline(c, entry.Underline);
                            row.SetProtected(c, entry.Protected);
                        }
                        for (int c = take; c < newCols; c++) row.Cells[c] = def;
                        row.WrittenColumns = take;
                        row.PromptTextSpans = doublePromptText?[stream].ReadRow(start, take);
                        row.IsWrapped = wrapped;
                        row.WrappedColumns = wrapped ? take : null;
                        row.LineSize = size;
                        EmitRow(row, isHistory);
                    }

                    void FlushDoubleLine()
                    {
                        if (doubleStartPhys == -1) return;
                        int half = Math.Max(1, newCols / 2);
                        int startFlowIndex = flowedRows;

                        for (int s = 0; s < 2; s++)
                        {
                            var source = doubleStreams[s];
                            var chunks = doubleChunks[s];
                            var segments = doubleSegments[s];
                            chunks.Clear();
                            for (int segment = 0; segment < segments.Count; segment++)
                            {
                                int processed = segments[segment];
                                int segmentEnd = segment + 1 < segments.Count ? segments[segment + 1] : source.Count;
                                if (processed == segmentEnd) chunks.Add((segment, processed, 0, false)); // an empty line still has its row
                                while (processed < segmentEnd)
                                {
                                    int remaining = segmentEnd - processed;
                                    int take = Math.Min(remaining, half);
                                    if (take < remaining && take > 0 && source[processed + take - 1].Cell.IsWide) take--;
                                    if (take == 0) take = 1;
                                    chunks.Add((segment, processed, take, processed + take < segmentEnd));
                                    processed += take;
                                }
                            }
                        }

                        int rowsPerHalf = Math.Max(1, Math.Max(doubleChunks[0].Count, doubleChunks[1].Count));
                        // A line that lies in history stays there however many rows it becomes. One that straddles
                        // the top of the screen keeps as many rows in history as it had there.
                        int historyRows = doubleHistoryRows == doubleLine.Count ? int.MaxValue : doubleHistoryRows;
                        (int Row, int Column, bool PastLastColumn) PlaceDoubleAnchor(int stream, int segment, int offset, bool isEnd = false)
                        {
                            var chunks = doubleChunks[stream];
                            int chunk = 0;
                            int col = 0;
                            int searchOffset = isEnd && offset > doubleSegments[stream][segment] ? offset - 1 : offset;
                            for (int k = chunks.Count - 1; k >= 0; k--)
                            {
                                if (chunks[k].Segment != segment || chunks[k].Start > searchOffset) continue;
                                chunk = k;
                                col = offset - chunks[k].Start;
                                break;
                            }
                            bool pastLastColumn = col >= half;
                            if (pastLastColumn) col = isEnd ? half : half - 1;
                            int flowRow = startFlowIndex + (doubleLine.HasSecondRun ? chunk * 2 + stream : chunk);
                            return (flowRow, col, pastLastColumn);
                        }

                        foreach (var (kind, stream, segment, offset, image) in doubleTracked)
                        {
                            var (flowRow, col, pastLastColumn) = PlaceDoubleAnchor(stream, segment, offset);
                            switch (kind)
                            {
                                case 0: newCursorPhysRow = flowRow; newCursorPhysCol = col; _cursorOnDoubleLine = true; _cursorWaitsAtDoubleRowEnd = pastLastColumn; break;
                                case 1: newMainSavedPhysRow = flowRow; newMainSavedPhysCol = col; mainSavedOnDoubleLine = true; mainSavedWaitsAtDoubleRowEnd = pastLastColumn; break;
                                // A mark just past a filled row has no cell to name: it is dropped, as on an ordinary
                                // line, rather than moved onto the character before it.
                                case 3: if (!pastLastColumn) { newCommandStartPhysRow = flowRow; newCommandStartPhysCol = col; } break;
                                case 4: if (!pastLastColumn) { newOutputStartPhysRow = flowRow; newOutputStartPhysCol = col; } break;
                                case 5: imagePlacements.Add((image!, flowRow, Math.Min(col, newCols - 1))); break;
                                default: newLastCharPhysRow = flowRow; newLastCharPhysCol = col; break;
                            }
                        }

                        if (doublePromptAnchors != null)
                        {
                            foreach (var (anchor, stream, segment, offset) in doublePromptAnchors)
                            {
                                var position = PlaceDoubleAnchor(stream, segment, offset, anchor.IsEnd);
                                anchor.Placement = (position.Row, position.Column);
                            }
                            doublePromptAnchors.Clear();
                        }

                        for (int r = 0; r < rowsPerHalf; r++)
                        {
                            bool lastRowOfHalf = r == rowsPerHalf - 1;
                            EmitDoubleRow(0, r, doubleLine.Size0, lastRowOfHalf, flowedRows - startFlowIndex < historyRows);
                            if (doubleLine.HasSecondRun) EmitDoubleRow(1, r, doubleLine.Size1, lastRowOfHalf, flowedRows - startFlowIndex < historyRows);
                        }

                        historyRowCount += Math.Min(flowedRows - startFlowIndex, historyRows);
                        doubleHistoryRows = 0;
                        logicalIdx++;
                        doubleStreams[0].Clear();
                        doubleStreams[1].Clear();
                        doublePromptText?[0].Clear();
                        doublePromptText?[1].Clear();
                        doubleSegments[0].Clear();
                        doubleSegments[1].Clear();
                        doubleTracked.Clear();
                        doubleStartPhys = -1;
                        doubleLine.Reset();
                    }

                    for (int i = 0; i < totalPhysRows; i++)
                    {
                        TerminalRow physRow;
                        if (i < oldScrollbackCount)
                        {
                            // Read the paged row in place: its cells into the one reused row, its side
                            // tables borrowed (the reflow only reads them).
                            int storeRow = i - oldRowsReleased;
                            _scrollback.GetRow(storeRow).CopyTo(scrollbackRow.Cells);
                            scrollbackRow.IsWrapped = _scrollback.IsRowWrapped(storeRow);
                            scrollbackRow.LineSize = _scrollback.GetLineSize(storeRow);
                            scrollbackRow.RestoreSideTables(_scrollback.GetExtendedTextMap(storeRow), _scrollback.GetHyperlinkMap(storeRow), _scrollback.GetUnderlineMap(storeRow), _scrollback.GetTextSizingMap(storeRow));
                            scrollbackRow.WrittenColumns = _scrollback.GetWrittenColumns(storeRow);
                            if (_promptAnchors != null) scrollbackRow.PromptTextSpans = _scrollback.GetPromptTextSpans(storeRow);
                            scrollbackRow.WrappedColumns = _scrollback.GetWrappedColumns(storeRow);
                            physRow = scrollbackRow;
                        }
                        else
                        {
                            int vpRow = i - oldScrollbackCount;
                            physRow = vpRow < actualVpLen ? _viewport[vpRow] : new TerminalRow(oldCols, Theme.Foreground, Theme.Background);
                        }

                        // A double-size line holds half the columns, so it has no place in a logical line that
                        // re-wraps at the page width: it ends the line before it and re-wraps on its own.
                        if (physRow.LineSize != LineSize.SingleWidth && physRow.GetTextSizingMap() is not { Count: > 0 })
                        {
                            if (lineStartPhys != -1)
                            {
                                FlowLine(logicalIdx++, lineLen, lineStartPhys, i);
                                lineStartPhys = -1;
                            }
                            LineSize below = LineSizeAtPhys(i + 1, oldRowsReleased);
                            LineSize twoBelow = LineSizeAtPhys(i + 2, oldRowsReleased);
                            int stream = doubleLine.Add(i, physRow.LineSize, physRow.IsWrapped, below, twoBelow);
                            if (stream == -1)
                            {
                                FlushDoubleLine();
                                stream = doubleLine.Add(i, physRow.LineSize, physRow.IsWrapped, below, twoBelow);
                            }
                            if (doubleStartPhys == -1) doubleStartPhys = i;
                            AddDoubleRow(physRow, i, stream, doubleLine.LastRowStartsNewLine);
                            if (i < oldScrollbackCount && i - oldRowsReleased + 1 == _scrollback.OldestPageRowCount)
                                oldRowsReleased += _scrollback.ReleaseOldestPage();
                            continue;
                        }
                        FlushDoubleLine();
                        var promptAnchors = promptAnchorsByRow?.GetValueOrDefault(i);

                        // Multi-line rectangles are physical grid content. Keep their rows together
                        // as fixed layout barriers; ordinary logical lines on either side still reflow.
                        if (physRow.GetTextSizingMap() is { Count: > 0 })
                        {
                            if (lineStartPhys != -1)
                            {
                                FlowLine(logicalIdx++, lineLen, lineStartPhys, i);
                                lineStartPhys = -1;
                            }
                            var sizedRow = ResizeSizedPhysicalRow(physRow, newCols, newRows);
                            if (linePromptText != null)
                            {
                                linePromptText.Append(physRow, 0, 0, sizedRow.WrittenColumns);
                                sizedRow.PromptTextSpans = linePromptText.ReadRow(0, sizedRow.WrittenColumns);
                                linePromptText.Clear();
                            }
                            if (i == absCursorPhysicalIdx) { newCursorPhysRow = flowedRows; newCursorPhysCol = Math.Min(_cursorCol, newCols); }
                            if (i == absMainSavedIdx) { newMainSavedPhysRow = flowedRows; newMainSavedPhysCol = Math.Min(_savedCursors.Main.Col, newCols); }
                            if (i == absAltSavedIdx) { newAltSavedPhysRow = flowedRows; newAltSavedPhysCol = Math.Min(_savedCursors.Alt.Col, newCols); }
                            if (i == absCommandStartIdx && _commandStartMark is ShellIntegrationMark sizedCs)
                            { newCommandStartPhysRow = flowedRows; newCommandStartPhysCol = Math.Min(sizedCs.Column, newCols); }
                            if (i == absOutputStartIdx && _commandOutputStartMark is ShellIntegrationMark sizedOs)
                            { newOutputStartPhysRow = flowedRows; newOutputStartPhysCol = Math.Min(sizedOs.Column, newCols); }
                            if (promptAnchors != null)
                                foreach (var anchor in promptAnchors)
                                    anchor.Placement = (flowedRows, Math.Min(anchor.Mark.Column, anchor.IsEnd ? newCols : newCols - 1));
                            for (int k = unanchoredImages.Count - 1; k >= 0; k--)
                                if (unanchoredImages[k].CellY == i)
                                {
                                    var image = unanchoredImages[k];
                                    imagePlacements.Add((image, flowedRows, Math.Min(image.CellX, newCols - 1)));
                                    unanchoredImages.RemoveAt(k);
                                }
                            bool sizedHistory = i < oldScrollbackCount;
                            EmitRow(sizedRow, sizedHistory);
                            if (sizedHistory) historyRowCount++;
                            logicalIdx++;
                            if (i < oldScrollbackCount && i - oldRowsReleased + 1 == _scrollback.OldestPageRowCount)
                                oldRowsReleased += _scrollback.ReleaseOldestPage();
                            continue;
                        }

                        if (lineStartPhys == -1)
                        {
                            lineStartPhys = i;
                            lineLen = 0;
                            sourceRowOffsets?.Clear();
                        }
                        sourceRowOffsets?.Add(lineLen);
                        if (promptAnchors != null)
                            foreach (var anchor in promptAnchors)
                                linePromptAnchors!.Add((anchor, lineLen + anchor.Mark.Column));

                        // One physical row adds at most its own cells plus a right-prompt fill up to newCols.
                        EnsureLineCapacity(lineLen + physRow.Cells.Length + newCols + 4);

                        // Cursor Tracking
                        if (i == absCursorPhysicalIdx)
                        {
                            cursorLogicalIdx = logicalIdx;
                            cursorInLogicalOffset = lineLen + _cursorCol;
                        }

                        if (i == absMainSavedIdx)
                        {
                            mainSavedLogicalIdx = logicalIdx;
                            mainSavedInLogicalOffset = lineLen + _savedCursors.Main.Col;
                        }

                        if (i == absAltSavedIdx)
                        {
                            altSavedLogicalIdx = logicalIdx;
                            altSavedInLogicalOffset = lineLen + _savedCursors.Alt.Col;
                        }

                        if (i == absCommandStartIdx && _commandStartMark is ShellIntegrationMark cs)
                        {
                            commandStartLogicalIdx = logicalIdx;
                            commandStartInLogicalOffset = lineLen + cs.Column;
                        }

                        if (i == absOutputStartIdx && _commandOutputStartMark is ShellIntegrationMark os)
                        {
                            outputStartLogicalIdx = logicalIdx;
                            outputStartInLogicalOffset = lineLen + os.Column;
                        }

                        int validLen = physRow.WrappedColumns ?? physRow.Cells.Length;

                        // HEURISTIC: TUI Border Protection
                        // If a line is marked as Wrapped, but it ends with a box-drawing character OR a colored background,
                        // it is likely a fixed-width TUI element that should NOT flow into the next line on resize.
                        bool ignoreWrap = false;
                        if (physRow.IsWrapped)
                        {
                            // 1. Check for TUI Background Fill (at the very edge)
                            // TUI apps often fill the background with a specific color (e.g. blue for MC).
                            // If the last cell has a non-default background AND is a SPACE, it likely hit the edge of a panel.
                            // We must NOT trigger this for regular text (e.g. "Hint" with black BG), or it won't reflow.
                            if (physRow.Cells.Length > 0)
                            {
                                // Scan backwards for the last actual content (skipping newly allocated nulls from resize)
                                TerminalCell lastCell = default;
                                bool found = false;
                                for (int k = physRow.Cells.Length - 1; k >= 0; k--)
                                {
                                    if (physRow.Cells[k].Character != '\0')
                                    {
                                        lastCell = physRow.Cells[k];
                                        found = true;
                                        break;
                                    }
                                }

                                if (found && lastCell.Character == ' ' && !lastCell.IsDefaultBackground)
                                {
                                    ignoreWrap = true;
                                }
                                else
                                {
                                    // 2. Check for Border Characters (ignoring trailing spaces)
                                    for (int k = physRow.Cells.Length - 1; k >= 0; k--)
                                    {
                                        var c = physRow.Cells[k];
                                        char ch = c.Character;
                                        if (ch != ' ' && ch != '\0')
                                        {
                                            // Vertical bars, corners, etc.
                                            // U+2500 to U+257F are Box Drawing.
                                            // U+2580 to U+259F are Block Elements (Full Block, Shades, etc.) used for scrollbars/shadows.
                                            // U+FF00 to U+FFEF are Halfwidth and Fullwidth Forms (includes Fullwidth Pipe U+FF5C).
                                            // '|' is standard vertical bar (U+007C).
                                            // '+' and '-' can be ASCII borders.
                                            // '>' is often used by MC to indicate horizontal scroll overflow.
                                            if (ch == '|' || ch == '+' || ch == '-' || ch == '>' ||
                                               (ch >= '─' && ch <= '╿') ||
                                               (ch >= '▀' && ch <= '▟') ||
                                               (ch >= '＀' && ch <= '￯'))
                                            {
                                                ignoreWrap = true;
                                            }
                                            // Special Case: MC Headers like ".[^]" often end with ']' or '^'.
                                            // These are text characters, so we can't protect them globally (would break text wrapping).
                                            // However, in TUI headers, they typically have a specific background color.
                                            // Also protect Arrows '↑' (U+2191) and '↓' (U+2193) which are sometimes used as sort indicators.
                                            else if ((ch == ']' || ch == '[' || ch == '^' || ch == '↑' || ch == '↓') && !c.IsDefaultBackground)
                                            {
                                                ignoreWrap = true;
                                            }
                                            break;
                                        }
                                    }
                                }
                            }
                        }

                        if (!physRow.IsWrapped || ignoreWrap)
                        {
                            // Smart trimming: Calculate last relevant content index
                            // Include cells that are non-space OR have non-default background
                            int lastContentIdx = -1;
                            // A hyperlink counts as content even on a blank cell. OSC 8 spans
                            // routinely include trailing spaces, and those columns carry no
                            // signal in the cell itself - trimming them here dropped their
                            // links for good, since everything past validLen never enters the
                            // logical stream. HasExtendedText is checked for the same reason, and so is a styled or
                            // colored underline (#270): drawn on blanks too, an editor squiggle on trailing whitespace.
                            bool rowHasLinks = physRow.GetHyperlinkMap() is { Count: > 0 };
                            bool rowHasUnderlines = physRow.GetUnderlineMap() is { Count: > 0 };
                            bool rowHasProtection = physRow.HasProtectedCells; // DECSCA text survives the trim like a styled underline
                            for (int scan = 0; scan < physRow.Cells.Length; scan++)
                            {
                                var cell = physRow.Cells[scan];
                                if ((cell.Character != ' ' && cell.Character != '\0') || !cell.IsDefaultBackground || cell.HasExtendedText
                                    || (rowHasLinks && physRow.GetHyperlink(scan) != null)
                                    || (rowHasUnderlines && physRow.GetUnderline(scan) != null)
                                    || (rowHasProtection && physRow.IsProtected(scan)))
                                {
                                    lastContentIdx = scan;
                                }
                            }

                            // Determine valid length based on content
                            if (lastContentIdx >= 0)
                            {
                                validLen = lastContentIdx + 1;
                            }
                            else
                            {
                                validLen = 0;
                            }

                            // Special case: Preserve padding up to the cursor if it's on this row
                            if (i == absCursorPhysicalIdx && _cursorCol > validLen)
                            {
                                validLen = _cursorCol;
                            }

                            // Same rule for a tracked shell mark: an OSC 133;B on a prompt whose
                            // tail is blank (every prompt that ends in a space, once the line is
                            // empty) would otherwise have its column trimmed out of the logical
                            // stream and the mark would be dropped by a resize that changed
                            // nothing about where the prompt ends.
                            if (i == absCommandStartIdx && _commandStartMark is ShellIntegrationMark csPad && csPad.Column > validLen)
                            {
                                validLen = csPad.Column;
                            }

                            if (i == absOutputStartIdx && _commandOutputStartMark is ShellIntegrationMark osPad && osPad.Column > validLen)
                            {
                                validLen = osPad.Column;
                            }

                        }

                        // Improved sparse row detection: Find the LARGEST contiguous gap
                        // This preserves middle content (e.g. "Left ... Middle ... Right")
                        bool isSparseRowRepositioned = false;
                        if (!physRow.IsWrapped && i >= Math.Max(0, absCursorPhysicalIdx - 2) && i <= absCursorPhysicalIdx)
                        {
                            // Find largest gap strictly BETWEEN content
                            // We need to know if the gap is followed by content, otherwise it's just trailing space
                            // Scan logic:
                            // 1. Identify all gaps.
                            // 2. Identify the gap that is:
                            //    a) Large (> 10)
                            //    b) Followed by content (not end of line)
                            //    c) The largest such gap in the row

                            int bestGapStart = -1;
                            int bestGapLength = 0;

                            int currentScanStart = -1;
                            int currentScanLength = 0;

                            // First we need to find the "end of row content" to ignore trailing spaces
                            int lastContentIndex = -1;
                            for (int scan = physRow.Cells.Length - 1; scan >= 0; scan--)
                            {
                                var cell = physRow.Cells[scan];
                                if ((cell.Character != ' ' && cell.Character != '\0') || physRow.GetUnderline(scan) != null || physRow.IsProtected(scan))
                                {
                                    lastContentIndex = scan;
                                    break;
                                }
                            }

                            if (lastContentIndex > 0)
                            {
                                // ONLY Scan up to lastContentIndex
                                // This ensures any gap we find implies there is content AFTER it.
                                for (int scan = 0; scan <= lastContentIndex; scan++)
                                {
                                    var cell = physRow.Cells[scan];
                                    // Visible decoration is authored content, never an adjustable layout gap.
                                    bool isSpace = (cell.Character == ' ' || cell.Character == '\0') && physRow.GetUnderline(scan) == null && !physRow.IsProtected(scan);

                                    if (isSpace)
                                    {
                                        if (currentScanStart == -1) currentScanStart = scan;
                                        currentScanLength++;
                                    }
                                    else
                                    {
                                        if (currentScanStart != -1)
                                        {
                                            if (currentScanLength > bestGapLength)
                                            {
                                                bestGapLength = currentScanLength;
                                                bestGapStart = currentScanStart;
                                            }
                                            currentScanStart = -1;
                                            currentScanLength = 0;
                                        }
                                    }
                                }
                                // Check gap if content resumes exactly at lastContentIndex? handled by loop
                                // The loop stops AT lastContentIndex. If the character at lastContentIndex is content,
                                // the else block triggers and we check the gap before it. Correct.
                            }

                            // Determine threshold for gap
                            // Standard: 10 spaces
                            // Special: 2 spaces IF the content touches the right edge (implies a shrunk right-prompt)
                            bool isRightPinned = lastContentIndex == physRow.Cells.Length - 1;
                            int gapThreshold = isRightPinned ? 2 : 10;

                            // Only a block already against the right edge is a right prompt, by the same
                            // rule GridQueryReader uses (zsh's RPROMPT stops one column short). Without
                            // this, the last rows of padded output above the prompt - a printf table whose
                            // `%-10s %5s` columns leave a 10-space gap - were pushed to the new right edge
                            // on every widening resize, such as a scale change re-snapping the cell width.
                            bool isNearRightEdge = lastContentIndex >= physRow.Cells.Length - 1 - GridQueryReader.MaxRightPromptIndent;

                            if (isNearRightEdge && bestGapLength >= gapThreshold)
                            {
                                // We found a split!
                                // Left+Middle = 0 .. bestGapStart (exclusive)
                                // Gap = bestGapStart .. bestGapStart + bestGapLength
                                // Right = bestGapStart + bestGapLength .. lastContentIndex (inclusive)

                                int gapStart = bestGapStart;
                                int gapEnd = bestGapStart + bestGapLength;
                                int rightStart = gapEnd;
                                int rightEnd = lastContentIndex;

                                // Extract Left+Middle
                                linePromptText?.Append(physRow, lineLen, 0, gapStart);
                                for (int k = 0; k < gapStart; k++)
                                {
                                    line[lineLen++] = (physRow.Cells[k], physRow.GetExtendedText(k), physRow.GetHyperlink(k), physRow.GetUnderline(k), physRow.IsProtected(k));
                                }

                                // Calculate new position
                                int rightBlockWidth = rightEnd - rightStart + 1;
                                int newRightPos = newCols - rightBlockWidth;

                                int currentPos = lineLen; // This is effectively gapStart

                                if (newRightPos > currentPos + 2 && (newRightPos + rightBlockWidth) <= newCols)
                                {
                                    // Fill spaces
                                    var spaceFill = new TerminalCell(' ', Theme.Foreground, Theme.Background, false, false, true, true);
                                    for (int s = currentPos; s < newRightPos; s++)
                                    {
                                        line[lineLen++] = (spaceFill, null, null, null, false);
                                    }
                                    // Add right content
                                    linePromptText?.Append(physRow, lineLen, rightStart, rightBlockWidth);
                                    for (int k = rightStart; k <= rightEnd; k++)
                                    {
                                        line[lineLen++] = (physRow.Cells[k], physRow.GetExtendedText(k), physRow.GetHyperlink(k), physRow.GetUnderline(k), physRow.IsProtected(k));
                                    }
                                }
                                else
                                {
                                    // Truncate/Squish
                                    var spaceFill = new TerminalCell(' ', Theme.Foreground, Theme.Background, false, false, true, true);
                                    line[lineLen++] = (spaceFill, null, null, null, false);
                                    line[lineLen++] = (spaceFill, null, null, null, false);

                                    int available = newCols - lineLen;
                                    if (available > 0)
                                    {
                                        int take = Math.Min(available, rightBlockWidth);
                                        int startOffset = rightBlockWidth - take;
                                        linePromptText?.Append(physRow, lineLen, rightStart + startOffset, take);
                                        for (int k = rightStart + startOffset; k <= rightEnd; k++)
                                            line[lineLen++] = (physRow.Cells[k], physRow.GetExtendedText(k), physRow.GetHyperlink(k), physRow.GetUnderline(k), physRow.IsProtected(k));
                                    }
                                }
                                isSparseRowRepositioned = true;
                            }

                        }

                        // Normal processing if not sparse row or repositioning failed
                        if (!isSparseRowRepositioned)
                        {
                            linePromptText?.Append(physRow, lineLen, 0, validLen);
                            for (int k = 0; k < validLen; k++)
                                line[lineLen++] = (physRow.Cells[k], physRow.GetExtendedText(k), physRow.GetHyperlink(k), physRow.GetUnderline(k), physRow.IsProtected(k));
                        }

                        if (!physRow.IsWrapped || ignoreWrap)
                        {
                            FlowLine(logicalIdx, lineLen, lineStartPhys, i == totalPhysRows - 1 ? lastLineEnd : i + 1);
                            logicalIdx++;
                            lineStartPhys = -1;
                        }

                        // Everything this row held is in `line` or already flowed, so once the oldest
                        // old page is fully read it goes back to the pool, where the new store's next
                        // page picks up its array. Built side by side, the new store used to allocate
                        // a second scrollback and the pool then kept the old one (~75 MB measured over
                        // three 100k-line panes).
                        if (i < oldScrollbackCount && i - oldRowsReleased + 1 == _scrollback.OldestPageRowCount)
                        {
                            oldRowsReleased += _scrollback.ReleaseOldestPage();
                        }
                    }

                    if (lineStartPhys != -1)
                    {
                        FlowLine(logicalIdx, lineLen, lineStartPhys, lastLineEnd);
                        logicalIdx++;
                    }
                    FlushDoubleLine();

                    // 6. Final Layout (Anchor-to-Top of Viewport)
                    // We want _scrollback to contain AT LEAST 'historyRowCount'.
                    // But if the remaining lines (viewport content) > newRows, we must push some of them to SB (Shrink).
                    int total = flowedRows;

                    // Base split: Everything that was history stays history.
                    int sbCount = historyRowCount;

                    // Shrink Adjustment: If active content doesn't fit in new viewport, overflow goes to SB.
                    int activeContentSize = total - historyRowCount;
                    if (activeContentSize > newRows)
                    {
                        sbCount += (activeContentSize - newRows);
                    }

                    // Ensure safety
                    sbCount = Math.Clamp(sbCount, 0, total);
                    int vpCount = total - sbCount;

                    // History rows are already in the new pages; the viewport's overflow follows them.
                    int overflowRows = sbCount - historyRowCount;
                    for (int i = 0; i < overflowRows; i++)
                    {
                        // Carry each reflowed row's side tables into the rebuilt
                        // scrollback; extended graphemes must survive reflow.
                        newScrollback.AppendRow(activeRows[i]);
                    }

                    int discardedRows = (int)newScrollback.TotalRowsEvicted;
                    var oldScrollback = _scrollback;
                    _scrollback = newScrollback;
                    oldScrollback.Clear();

                    // Re-anchor the shell-integration marks now that the new store exists: the
                    // rebuild reads _scrollback.Generation, which must be the *new* epoch. A mark
                    // the flow could not place comes back null.
                    _commandStartMark = RebuildTrackedMark(
                        _commandStartMark, newCommandStartPhysRow, newCommandStartPhysCol, discardedRows, newCols);
                    _commandOutputStartMark = RebuildTrackedMark(
                        _commandOutputStartMark, newOutputStartPhysRow, newOutputStartPhysCol, discardedRows, newCols);
                    if (_promptAnchors != null)
                    {
                        if (promptEndTrimmed && lastFlowedText.Row >= 0)
                            _promptAnchors[1].Placement = lastFlowedText;
                        ShellIntegrationMark? RebuildPrompt(ReflowPromptAnchor anchor) =>
                            RebuildTrackedMark(anchor.Mark, anchor.Placement.Row, anchor.Placement.Column, discardedRows, newCols, anchor.IsEnd);
                        _reflowedPrimaryPrompt = RebuildPrompt(_promptAnchors[0]);
                        _reflowedPromptEnd = RebuildPrompt(_promptAnchors[1]);
                        _reflowedSecondaryPrompts = new List<SecondaryClickPrompt>();
                        for (int index = 2; index < _promptAnchors.Length; index++)
                        {
                            if (RebuildPrompt(_promptAnchors[index]) is { } secondary)
                                _reflowedSecondaryPrompts.Add(new(secondary, _promptAnchors[index].HasWrittenText));
                        }
                        _reflowedSecondaryPrompts.Sort(static (left, right) => left.Mark.AbsoluteRow.CompareTo(right.Mark.AbsoluteRow));
                    }

                    // Fill viewport
                    // If vpCount < newRows (Growth), we will have empty space at the bottom (Top Anchoring).
                    _viewport = new TerminalRow[newRows];
                    int vIdx = 0;
                    for (int i = 0; i < vpCount; i++) _viewport[vIdx++] = activeRows[overflowRows + i];

                    // Pad remaining viewport rows (at the BOTTOM now)
                    while (vIdx < newRows)
                    {
                        _viewport[vIdx++] = new TerminalRow(newCols, Theme.Foreground, Theme.Background);
                    }

                    // 7. Restore Cursor
                    if (newCursorPhysRow != -1)
                    {
                        // newCursorPhysRow counts every flowed row; it may be in scrollback now.
                        if (newCursorPhysRow < sbCount)
                        {
                            // Cursor pushed to scrollback: clamp to the top of the viewport.
                            _cursorRow = 0;
                        }
                        else
                        {
                            _cursorRow = newCursorPhysRow - sbCount;
                        }
                        _cursorCol = Math.Clamp(newCursorPhysCol, 0, newCols);
                    }
                    else
                    {
                        _cursorRow = newRows - 1;
                        _cursorCol = 0;
                    }

                    if (newLastCharPhysRow != -1)
                    {
                        _lastCharOnDoubleLine = true;
                        _lastCharRow = newLastCharPhysRow >= sbCount ? newLastCharPhysRow - sbCount : -1;
                        _lastCharCol = newLastCharPhysRow >= sbCount ? newLastCharPhysCol : -1;
                    }

                    // 8. Reposition Images
                    if (imagePlacements.Count > 0)
                    {
                        var placementByImage = new Dictionary<TerminalImage, (int NewY, int NewX)>(ReferenceEqualityComparer.Instance);
                        foreach (var (image, newY, newX) in imagePlacements) placementByImage[image] = (newY, newX);

                        for (int i = _images.Count - 1; i >= 0; i--)
                        {
                            var img = _images[i];
                            if (img == null || !placementByImage.TryGetValue(img, out var placement)) continue;

                            img.CellY = placement.NewY - discardedRows;
                            img.CellX = placement.NewX;

                            // Prune if shifted out of history bounds
                            if (img.NativeRaster is null ? img.CellY + img.CellHeight < 0 : _source.DiscardImageBeforeOrigin(img))
                            {
                                _source.RetireImage(img);
                                _images.RemoveAt(i);
                            }
                        }
                    }

                    // 7b. Restore Saved Cursors
                    if (newMainSavedPhysRow != -1)
                    {
                        if (newMainSavedPhysRow < sbCount) _savedCursors.Main.Row = 0;
                        else _savedCursors.Main.Row = newMainSavedPhysRow - sbCount;
                        _savedCursors.Main.Col = Math.Clamp(newMainSavedPhysCol, 0, newCols);
                        if (mainSavedOnDoubleLine) _savedCursors.Main.IsPendingWrap = mainSavedWaitsAtDoubleRowEnd && (_savedCursors.Main.IsPendingWrap || _source.Modes.IsAutoWrapMode);
                    }
                    if (newAltSavedPhysRow != -1)
                    {
                        if (newAltSavedPhysRow < sbCount) _savedCursors.Alt.Row = 0;
                        else _savedCursors.Alt.Row = newAltSavedPhysRow - sbCount;
                        _savedCursors.Alt.Col = Math.Clamp(newAltSavedPhysCol, 0, newCols);
                    }

                    // 8. Conditional Cursor Row Clearing (REFINED)
                    // Clear ONLY truly empty padding rows on horizontal resize, not actual wrapped content.
                    // This prevents duplication in CMD while preserving oh-my-posh sparse prompts in PowerShell.
                    //
                    // Rationale:
                    // - Horizontal resize: Width changes cause line rewrapping. Some shells may duplicate prompts.
                    // - We only clear rows that are confirmed empty, not rows with actual content.
                    // - This preserves oh-my-posh right-aligned content that wraps to the next row.
                    if (newCols != oldCols)
                    {
                        if (_cursorRow >= 0 && _cursorRow < newRows && _cursorRow + 1 < newRows)
                        {
                            var nextRow = _viewport[_cursorRow + 1];

                            // Only clear if:
                            // 1. Row is NOT wrapped (not a continuation of a wrapped line)
                            // 2. Row is completely empty (no non-space content)
                            if (!nextRow.IsWrapped)
                            {
                                // Check if row has any actual content
                                bool hasContent = nextRow.LineSize != LineSize.SingleWidth || nextRow.GetTextSizingMap() is { Count: > 0 }
                                    || nextRow.GetUnderlineMap() is { Count: > 0 }
                                    || nextRow.HasProtectedCells;
                                for (int c = 0; c < nextRow.Cells.Length; c++)
                                {
                                    if (nextRow.Cells[c].Character != ' ' && nextRow.Cells[c].Character != '\0')
                                    {
                                        hasContent = true;
                                        break;
                                    }
                                }

                                // Only clear if truly empty (no content)
                                if (!hasContent)
                                {
                                    _viewport[_cursorRow + 1] = new TerminalRow(newCols, Theme.Foreground, Theme.Background);
                                }
                            }
                        }
                    }

                    // Explicitly check for cursor column overflow (Reflow safety)
                    _cursorCol = Math.Clamp(_cursorCol, 0, newCols);
                }
                catch (Exception ex)
                {
                    TerminalLogger.Error("Reflow failed; buffer reset to a clean state. " + ex);
                    // Failsafe: if reflow crashes, we just reset the buffer to a clean state to avoid permanent hang
                    // The content the marks named is gone with it, so they go too - a mark pointing
                    // into a blank buffer would resolve to a plausible row holding nothing.
                    _commandStartMark = null;
                    _commandOutputStartMark = null;
                    _scrollback = new ScrollbackPages(newCols, _sharedPagePool, _maxScrollbackBytes);
                    _viewport = new TerminalRow[newRows];
                    for (int i = 0; i < newRows; i++) _viewport[i] = new TerminalRow(newCols, Theme.Foreground, Theme.Background);
                    _cursorRow = 0;
                    _cursorCol = 0;
                }
            }
        }
    }
}
