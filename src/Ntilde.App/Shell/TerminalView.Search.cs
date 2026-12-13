using Avalonia;
using Ntilde.VT;

namespace Ntilde.Shell
{
    /// <summary>
    /// Find in the buffer: the matches, moving between them, and scrolling one into view.
    /// </summary>
    public partial class TerminalView
    {
        // Search state
        private List<SearchMatch> _searchMatches = new List<SearchMatch>();
        private int _activeSearchIndex = -1;
        private string _searchQuery = string.Empty;
        private bool _searchUseRegex;
        private bool _searchCaseSensitive;

        public event Action<int, int>? SearchStateChanged;
        internal event Action? SearchMatchNavigated;

        public void Search(string query, bool useRegex = false, bool caseSensitive = false)
        {
            if (_buffer == null) return;
            _searchQuery = query;
            _searchUseRegex = useRegex;
            _searchCaseSensitive = caseSensitive;
            _searchMatches = _buffer.FindMatches(query, useRegex, caseSensitive);
            _activeSearchIndex = _searchMatches.Count > 0 ? 0 : -1;

            if (_activeSearchIndex != -1)
            {
                ScrollToMatch(_searchMatches[_activeSearchIndex]);
            }

            SearchStateChanged?.Invoke(_activeSearchIndex + 1, _searchMatches.Count);
            InvalidateVisual();
        }

        public void NextMatch() => MoveSearchMatch(1);

        public void PrevMatch() => MoveSearchMatch(-1);

        private void MoveSearchMatch(int step)
        {
            if (_searchMatches.Count == 0) return;
            _activeSearchIndex = (_activeSearchIndex + step + _searchMatches.Count) % _searchMatches.Count;
            ScrollToMatch(_searchMatches[_activeSearchIndex]);
            SearchStateChanged?.Invoke(_activeSearchIndex + 1, _searchMatches.Count);
            SearchMatchNavigated?.Invoke();
            InvalidateVisual();
        }

        internal IEnumerable<Rect> GetActiveSearchMatchBounds()
        {
            if (_buffer is not { } buffer || _activeSearchIndex < 0 ||
                _metrics.CellWidth <= 0 || _metrics.CellHeight <= 0) yield break;

            // Use the same viewport and snapped cell edges as the painted search highlight.
            int rows = Rows;
            int cols = Cols;
            int first = Math.Max(0, buffer.TotalLines - rows - ScrollOffset);
            double renderScale = EffectiveRenderScaling;
            var grid = TerminalDrawOperation.CreatePixelGrid(_metrics, renderScale);
            var match = _searchMatches[_activeSearchIndex];
            if (match.LastAbsRow < first) yield break;
            for (int i = 0; i < match.SpanCount; i++)
            {
                var span = match.GetSpan(i);
                int row = span.AbsRow - first;
                if (row < 0) continue;
                if (row >= rows) break;
                LineSize lineSize = buffer.LineSizeAtAbsoluteRow(span.AbsRow);
                int logicalColumns = TerminalBuffer.ColumnsForLineSize(lineSize, buffer.Cols);
                var spans = BidiLayoutAt(span.AbsRow, logicalColumns)?.VisualSpans(span.StartCol, span.EndCol + 1)
                    ?? [(Start: span.StartCol, End: span.EndCol + 1)];
                int columnScale = lineSize == LineSize.SingleWidth ? 1 : 2;
                int visibleColumns = TerminalBuffer.ColumnsForLineSize(lineSize, cols);
                foreach (var visual in spans)
                {
                    int start = Math.Max(0, visual.Start);
                    int end = Math.Min(Math.Min(visibleColumns, logicalColumns), visual.End);
                    if (end <= start) continue;
                    int leftPx = grid.XForCol(start * columnScale);
                    int rightPx = grid.XForCol(end * columnScale);
                    yield return new Rect(leftPx / renderScale, grid.YForRowTop(row) / renderScale,
                        (rightPx - leftPx) / renderScale, grid.CellHeightPx / renderScale);
                }
            }
        }

        public void ClearSearch()
        {
            _searchQuery = string.Empty;
            _searchMatches.Clear();
            _activeSearchIndex = -1;
            SearchStateChanged?.Invoke(0, 0);
            InvalidateVisual();
        }

        private void RefreshSearchAfterResize()
        {
            if (_buffer == null || string.IsNullOrEmpty(_searchQuery)) return;
            _searchMatches = _buffer.FindMatches(_searchQuery, _searchUseRegex, _searchCaseSensitive);
            _activeSearchIndex = _searchMatches.Count == 0 ? -1 : Math.Clamp(_activeSearchIndex, 0, _searchMatches.Count - 1);
            if (_activeSearchIndex >= 0) ScrollToMatch(_searchMatches[_activeSearchIndex]);
            SearchStateChanged?.Invoke(_activeSearchIndex + 1, _searchMatches.Count);
            InvalidateVisual();
        }

        private void ScrollToMatch(SearchMatch match)
        {
            if (_buffer == null) return;

            int totalLines = _buffer.TotalLines;
            int viewportRows = _buffer.Rows;

            // match.AbsRow is 0-indexed from top of scrollback
            // Current viewport shows [totalLines - viewportRows - _scrollOffset, totalLines - _scrollOffset]

            int viewTop = totalLines - viewportRows - _scrollOffset;
            int viewBottom = totalLines - _scrollOffset;

            int matchRows = match.LastAbsRow - match.AbsRow + 1;
            if (match.SpanCount > 1 && matchRows <= viewportRows)
            {
                if (match.AbsRow < viewTop || match.LastAbsRow >= viewBottom)
                {
                    int top = Math.Clamp(match.AbsRow - (viewportRows - matchRows) / 2, 0, totalLines - viewportRows);
                    ScrollOffset = totalLines - viewportRows - top;
                }
                return;
            }

            if (match.AbsRow < viewTop || match.AbsRow >= viewBottom)
            {
                // Put match in the middle if possible
                int newScrollOffset = totalLines - match.AbsRow - (viewportRows / 2);
                ScrollOffset = Math.Max(0, Math.Min(newScrollOffset, totalLines - viewportRows));
            }
        }
    }
}
