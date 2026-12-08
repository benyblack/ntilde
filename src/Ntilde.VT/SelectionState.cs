using System;
using System.Collections.Generic;
using System.Text;

namespace Ntilde.VT
{
    /// <summary>
    /// Manages text selection state in the terminal.
    /// </summary>
    public class SelectionState
    {
        public bool IsActive { get; set; }
        public (int Row, int Col) Start { get; set; }
        public (int Row, int Col) End { get; set; }

        /// <summary>
        /// <see cref="TerminalBuffer.ContentEpoch"/> of the buffer when the selection was begun, for a holder that ties
        /// it to those rows (a view does, for what the user selects). The rows it names are positions, and a wholesale
        /// replacement of the buffer's rows (a state import) puts other text at them: such a selection is then neither
        /// copied nor drawn (<see cref="IsCurrentFor"/>). Null, the default, ties it to nothing: a selection built for
        /// one capture of one buffer is current for it.
        /// </summary>
        public long? ContentEpoch { get; set; }

        /// <summary>
        /// A copy of the selection as it is now, for a reader that must see one state (a draw operation: the view goes on
        /// changing its own, and the epoch check and the coordinates a frame uses must be those of the same moment).
        /// </summary>
        public SelectionState Copy() => new() { IsActive = IsActive, Start = Start, End = End, ContentEpoch = ContentEpoch };

        /// <summary>
        /// Whether the selection was made on the rows <paramref name="buffer"/> holds now. Read under the buffer's
        /// read lock when the answer guards a read of the rows.
        /// </summary>
        public bool IsCurrentFor(TerminalBuffer buffer) => IsCurrentFor(buffer.ContentEpoch);

        /// <summary>Whether the selection was made on the rows of a buffer at <paramref name="contentEpoch"/>.</summary>
        public bool IsCurrentFor(long contentEpoch) => ContentEpoch is not long epoch || epoch == contentEpoch;

        public SelectionState()
        {
            Clear();
        }

        public void Clear()
        {
            IsActive = false;
            Start = (0, 0);
            End = (0, 0);
            ContentEpoch = null;
        }

        /// <summary>
        /// Normalizes the selection so Start is always before End.
        /// </summary>
        private (int StartRow, int StartCol, int EndRow, int EndCol) Normalize()
        {
            var (startRow, startCol) = Start;
            var (endRow, endCol) = End;

            if (startRow > endRow || (startRow == endRow && startCol > endCol))
            {
                // Swap start and end
                return (endRow, endCol, startRow, startCol);
            }

            return (startRow, startCol, endRow, endCol);
        }

        /// <summary>
        /// Gets the ranges of selected cells for rendering.
        /// Returns tuples of (Row, ColStart, ColEnd) for each row that has selection.
        /// </summary>
        public IEnumerable<(int Row, int ColStart, int ColEnd)> GetSelectedRanges(int maxCols)
        {
            if (!IsActive) yield break;

            var (startRow, startCol, endRow, endCol) = Normalize();

            if (startRow == endRow)
            {
                // Selection on single row
                yield return (startRow, startCol, endCol);
            }
            else
            {
                // Multi-row selection
                // First row: from startCol to end of line
                yield return (startRow, startCol, maxCols - 1);

                // Middle rows: entire lines
                for (int row = startRow + 1; row < endRow; row++)
                {
                    yield return (row, 0, maxCols - 1);
                }

                // Last row: from start of line to endCol
                yield return (endRow, 0, endCol);
            }
        }

        /// <summary>
        /// Extracts the selected text from the buffer; empty when the selection was made on rows the buffer no
        /// longer holds (<see cref="ContentEpoch"/>). The caller holds the buffer's read lock.
        /// </summary>
        public string GetSelectedText(TerminalBuffer buffer)
        {
            if (!IsActive || !IsCurrentFor(buffer)) return string.Empty;

            var (startRow, startCol, endRow, endCol) = Normalize();
            var sb = new StringBuilder();

            for (int row = startRow; row <= endRow; row++)
            {
                int colStart = (row == startRow) ? startCol : 0;
                int colEnd = (row == endRow) ? endCol : buffer.Cols - 1;

                // Extract text from this row
                for (int col = colStart; col <= colEnd; col++)
                {
                    var cell = buffer.GetCellAbsolute(col, row);
                    if (cell.IsWideContinuation || buffer.GetTextSizingAbsolute(col, row) is { IsAnchor: false }) continue;
                    sb.Append(buffer.GetGraphemeAbsolute(col, row));
                }

                // Add line break if not the last row
                if (row < endRow)
                {
                    sb.AppendLine();
                }
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Checks if a specific cell is selected.
        /// </summary>
        public bool IsCellSelected(int row, int col)
        {
            if (!IsActive) return false;

            var (startRow, startCol, endRow, endCol) = Normalize();

            if (row < startRow || row > endRow) return false;

            if (row == startRow && row == endRow)
            {
                return col >= startCol && col <= endCol;
            }
            else if (row == startRow)
            {
                return col >= startCol;
            }
            else if (row == endRow)
            {
                return col <= endCol;
            }
            else
            {
                return true; // Middle rows are fully selected
            }
        }

        public (bool IsSelected, int StartCol, int EndCol) GetSelectionRangeForRow(int row, int maxCols)
        {
            if (!IsActive) return (false, 0, 0);

            var (startRow, startCol, endRow, endCol) = Normalize();

            if (row < startRow || row > endRow) return (false, 0, 0);

            int s = 0;
            int e = maxCols - 1;

            if (row == startRow) s = startCol;
            if (row == endRow) e = endCol;

            return (true, s, e);
        }
    }
}
