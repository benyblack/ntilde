using Avalonia.Controls;
using Avalonia.Input.Platform;
using Ntilde.VT;

namespace Ntilde.Shell
{
    /// <summary>
    /// Selection and the clipboard: copying the selection, and selecting a word or a line.
    /// </summary>
    public partial class TerminalView
    {
        /// <summary>
        /// Test-only seam for exercising the Ctrl+C-with-selection carve-out (both the legacy
        /// path and its interaction with the kitty keyboard protocol) without driving real
        /// pointer events to build a selection.
        /// </summary>
        internal void SetSelectionForTest(int startRow, int startCol, int endRow, int endCol)
        {
            _selection.Start = (startRow, startCol);
            _selection.End = (endRow, endCol);
            _selection.IsActive = true;
            StampSelection(_buffer?.ContentEpoch ?? 0);
        }

        /// <summary>The selection of a frame with nothing selected: shared, since a frame only reads it.</summary>
        private static readonly SelectionState s_noSelection = new();

        /// <summary>
        /// The selection a frame is drawn from (UI thread): a copy of the view's as it is now, so the epoch it is judged
        /// against and the coordinates it draws are one moment's. Nothing selected, which is nearly every frame, allocates nothing.
        /// </summary>
        internal SelectionState SelectionForFrame() => _selection.IsActive ? _selection.Copy() : s_noSelection;

        /// <summary>Test-only: a drag selection in progress that is auto-scrolling, as an edge drag leaves it.</summary>
        internal void BeginEdgeDragForTest()
        {
            _isSelecting = true;
            StartAutoScroll(-1);
        }

        internal bool IsDraggingSelectionForTest => _isSelecting || (_autoScrollTimer?.IsEnabled ?? false);

        /// <summary>
        /// UI thread, wherever a selection is begun: ties it to the rows the buffer holds now. A restore of the
        /// buffer (a mux snapshot, on another thread) replaces every row and clears the selection in a posted
        /// callback; a copy that runs before that callback finds the stamp out of date under the read lock and
        /// copies nothing, where it used to read the old coordinates out of the new rows.
        /// </summary>
        /// <remarks>
        /// The epoch is read no later than the coordinates are: before them, or under the same hold of the read lock.
        /// A restore that lands between the two then leaves coordinates of the new rows with the old epoch, which reads
        /// as stale and copies nothing; the other order would give old coordinates the new epoch.
        /// </remarks>
        private void StampSelection(long epoch) => _selection.ContentEpoch = epoch;

        // Selection state
        private readonly SelectionState _selection = new SelectionState();
        private bool _isSelecting;

        /// <summary>
        /// Copies selected text to clipboard.
        /// </summary>
        public async Task<bool> CopySelectionToClipboard()
        {
            if (!_selection.IsActive || _buffer == null)
                return false;

            try
            {
                string text;
                _buffer.Lock.EnterReadLock();
                try { text = _selection.GetSelectedText(_buffer); }
                finally { _buffer.Lock.ExitReadLock(); }

                if (!string.IsNullOrEmpty(text))
                {
                    var topLevel = TopLevel.GetTopLevel(this);
                    var clipboard = Ntilde.Shell.Clipboard.HostClipboardAccess.Get(topLevel);
                    if (clipboard != null)
                    {
                        await clipboard.SetTextAsync(text);
                        return true;
                    }
                }
            }
            catch
            {
                // Clipboard operations can fail
            }

            return false;
        }

        /// <summary>
        /// Sets the system clipboard to the given text, sharing the <see cref="TopLevel"/>
        /// clipboard access path with <see cref="CopySelectionToClipboard"/>. Used by OSC 52
        /// clipboard-write handling (issue #268); the caller (TerminalPane) is responsible for
        /// the settings gate and base64 decoding, this method only performs the actual write.
        /// </summary>
        public async Task<bool> SetClipboardTextAsync(string text)
        {
            try
            {
                var topLevel = TopLevel.GetTopLevel(this);
                var clipboard = Ntilde.Shell.Clipboard.HostClipboardAccess.Get(topLevel);
                if (clipboard != null)
                {
                    await clipboard.SetTextAsync(text);
                    return true;
                }
            }
            catch
            {
                // Clipboard operations can fail
            }

            return false;
        }

        /// <summary>
        /// Returns selected text without copying to clipboard.
        /// </summary>
        public string? GetSelectedText()
        {
            if (!_selection.IsActive || _buffer == null)
                return null;

            _buffer.Lock.EnterReadLock();
            try { return _selection.GetSelectedText(_buffer); }
            finally { _buffer.Lock.ExitReadLock(); }
        }

        /// <summary>
        /// Clears the current selection.
        /// </summary>
        public void ClearSelection()
        {
            _selection.Clear();
            InvalidateVisual();
        }

        /// <summary>
        /// Checks if there's an active selection. One made on rows a state import has since replaced still is one until
        /// its clear (already on its way, see <see cref="StampSelection"/>) runs: it is still on screen, and Ctrl+C
        /// still means "copy" to the user (off macOS), not the interrupt byte. What it copies is nothing
        /// (<see cref="SelectionState.GetSelectedText"/> compares the epoch), so the stale rows are never read.
        /// </summary>
        public bool HasSelection() => _selection.IsActive;

        /// <summary>
        /// Selects a word at the given position (double-click behavior). <paramref name="epoch"/> is the buffer's
        /// content epoch read before <paramref name="row"/> was worked out (see <see cref="StampSelection"/>).
        /// </summary>
        private void SelectWord(int row, int col, long epoch)
        {
            if (_buffer == null) return;

            int startCol = col;
            int endCol = col;

            // ScreenToTerminal now returns absolute rows.
            // But SelectWord is usually called from visual clicks.
            // ScreenToTerminal handles the conversion, so 'row' passed here IS absolute row.
            // GetCellAbsolute is needed.

            _buffer.Lock.EnterReadLock();
            try
            {
                // Find word boundaries (non-whitespace characters)
                while (startCol > 0 && !IsWhitespace(_buffer.GetCellAbsolute(startCol - 1, row).Character))
                    startCol--;

                while (endCol < _buffer.Cols - 1 && !IsWhitespace(_buffer.GetCellAbsolute(endCol + 1, row).Character))
                    endCol++;
            }
            finally { _buffer.Lock.ExitReadLock(); }

            _selection.Start = (row, startCol);
            _selection.End = (row, endCol);
            _selection.IsActive = true;
            StampSelection(epoch);
        }

        /// <summary>
        /// Selects an entire line (triple-click behavior).
        /// </summary>
        private void SelectLine(int row, long epoch)
        {
            if (_buffer == null) return;

            _selection.Start = (row, 0);
            _selection.End = (row, _buffer.Cols - 1);
            _selection.IsActive = true;
            StampSelection(epoch);
        }

        /// <summary>
        /// Checks if a character is whitespace.
        /// </summary>
        private static bool IsWhitespace(char c)
        {
            return char.IsWhiteSpace(c) || c == '\0';
        }
    }
}
