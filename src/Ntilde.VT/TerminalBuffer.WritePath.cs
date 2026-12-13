using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Ntilde.VT.Storage;

namespace Ntilde.VT
{
    public partial class TerminalBuffer
    {
        public void WriteChar(char c)
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                WriteCharCore(c);
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
            Invalidate();
        }

        private void WriteCharCore(char c)
        {
            // Only treat as control if it's not a grapheme component (ZWJ, Variation Selectors)
            if (char.IsControl(c) && !char.IsSurrogate(c) && c != '\u200D' && !(c >= '\uFE00' && c <= '\uFE0F'))
            {
                _highSurrogateBuffer = null;
                HandleControlCode(c);
                _isAfterZwj = false;
                _lastCharCol = -1;
            }
            else
            {
                if (char.IsHighSurrogate(c))
                {
                    _highSurrogateBuffer = c;
                    return;
                }

                string grapheme;
                if (_highSurrogateBuffer.HasValue && char.IsLowSurrogate(c))
                {
                    grapheme = new string(new[] { _highSurrogateBuffer.Value, c });
                    _highSurrogateBuffer = null;
                }
                else
                {
                    _highSurrogateBuffer = null;
                    grapheme = c.ToString();
                }

                WriteGraphemeInternal(grapheme);
            }
        }

        private void FlushGrapheme()
        {
            // No-op in new simplified logic, but kept for compatibility if called elsewhere
            _highSurrogateBuffer = null;
        }

        private void HandleControlCode(char c)
        {
            if (c is '\r' or '\n' or '\u000B' or '\u000C' or '\b' or '\t')
                _pendingIsolates = default;
            // Cursor logic extracted from old WriteChar
            if (c == '\r')
            {
                _cursorCol = CarriageReturnColumnNoLock;
                _prevCursorCol = _cursorCol;
                _prevCursorRow = _cursorRow;
                _isPendingWrap = false;
            }
            else if (c == '\n' || c == '\u000B' || c == '\u000C') // LF, VT, FF
            {
                if (_cursorRow >= 0 && _cursorRow < Rows) _viewport[_cursorRow].IsWrapped = false;

                // VT100: LF moves to the same horizontal position on the next line. With New Line Mode (LNM)
                // it also returns, after the index as in xterm: a cursor between the margins at the bottom margin
                // scrolls the band first, then goes to the left margin (column 0 without margins).
                AdvanceCursorRowForLineFeed();
                if (Modes.IsLineFeedNewLineMode)
                {
                    _cursorCol = CarriageReturnColumnNoLock;
                }
                _isPendingWrap = false;
            }
            else if (c == '\b')
            {
                StepCursorBack(Modes.IsReverseWrapMode && Modes.IsAutoWrapMode, skipWideContinuation: true);
            }
            else if (c == '\t')
            {
                HorizontalTab();
            }
        }

        /// <summary>
        /// CUB (CSI Ps D). Without reverse-wraparound it clamps at column 0, exactly as before. With ?45 and
        /// auto-wrap (?7) both set each step is the same one BS takes (xterm's CursorBack serves both), so it
        /// may cross a soft wrap and a pending wrap is consumed first.
        /// </summary>
        public void CursorBackward(int count)
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                _pendingIsolates = default;
                SnapCursorToLineSizeNoLock();
                if (!(Modes.IsReverseWrapMode && Modes.IsAutoWrapMode))
                {
                    _cursorCol = Math.Max(LeftEdgeForCursorNoLock, _cursorCol - count);
                    _isPendingWrap = false;
                    return;
                }

                for (int step = 0; step < count; step++)
                {
                    if (!StepCursorBack(reverseWrap: true, skipWideContinuation: false)) break;
                }
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
        }

        /// <summary>
        /// One backward step (BS, or one column of CUB). BS lands on the lead cell of a wide glyph (<paramref name="skipWideContinuation"/>); CUB counts physical columns. Returns false when the cursor could not move.
        /// Reverse-wraparound (xterm ?45, only with ?7 set): a pending wrap is consumed without moving, and at the
        /// left edge the cursor returns to the last column of the previous row, but only across a soft wrap. A hard
        /// line break, the top of the screen and the top margin of the scrolling region holding the cursor are
        /// never crossed. Without it a pending wrap is cleared by the usual one-cell move.
        /// </summary>
        private bool StepCursorBack(bool reverseWrap, bool skipWideContinuation)
        {
            if (reverseWrap && _isPendingWrap)
            {
                _isPendingWrap = false;
                return true;
            }

            _isPendingWrap = false;
            SnapCursorToLineSizeNoLock();
            // The left margin stops the cursor while it is at or right of it; left of it, the first column does.
            int leftEdge = LeftEdgeForCursorNoLock;
            if (_cursorCol > leftEdge)
            {
                _cursorCol--;

                if (skipWideContinuation && _cursorRow >= 0 && _cursorRow < Rows)
                {
                    var row = _viewport[_cursorRow];
                    while (_cursorCol > leftEdge && row.Cells[_cursorCol].IsWideContinuation)
                    {
                        _cursorCol--;
                    }
                }

                return true;
            }

            if (!reverseWrap || _cursorRow <= 0 || _cursorRow >= Rows) return false;
            bool inRegion = _cursorRow >= ScrollTop && _cursorRow <= ScrollBottom;
            if (_cursorRow <= (inRegion ? ScrollTop : 0)) return false;
            var above = _viewport[_cursorRow - 1];
            // A row continues the row above only with the same line attribute: the row above a half of a
            // double-height line is its other half, and a line whose attribute changed is a line of its own.
            if (!above.IsWrapped || _viewport[_cursorRow].LineSize != above.LineSize) return false;

            _cursorRow--;
            _cursorCol = Math.Min(RightMargin, CursorRowLastColumnNoLock);
            var previous = _viewport[_cursorRow];
            while (skipWideContinuation && _cursorCol > 0 && previous.Cells[_cursorCol].IsWideContinuation)
            {
                _cursorCol--;
            }

            return true;
        }

        public void WriteContent(string text, bool ignored = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            WriteContent(text.AsSpan());
        }

        /// <summary>
        /// <see cref="WriteContent(string, bool)"/> for text the caller holds as a span: the parser hands over a run of
        /// printable ASCII straight from the output bytes, with no string made for it.
        /// </summary>
        public void WriteContent(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty) return;

            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                WriteContentCore(text);
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
            Invalidate();
        }

        /// <summary>
        /// Whether a run of printable ASCII may be stored in one pass (<see cref="TryWriteAsciiRun"/>). On except in the
        /// tests that compare the two paths: off, every character takes <see cref="WriteGraphemeInternal"/>.
        /// </summary>
        internal bool BulkAsciiWrite { get; set; } = true;

        /// <summary>
        /// Stores the leading run of printable ASCII of <paramref name="text"/> into consecutive cells of the cursor row
        /// and returns how many characters it took, or 0 when the next character has to take
        /// <see cref="WriteGraphemeInternal"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Most output is printable ASCII written with one pen onto a plain row, and for such a character nearly all of
        /// <see cref="WriteGraphemeInternal"/> is checks that find nothing to do: it is one column wide, attaches to
        /// nothing, and has no extended text. This is that path with the checks made once per run instead of once per
        /// character, and it must leave the buffer exactly as the per-character path would
        /// (<c>BulkAsciiWriteTests</c> compares the two).
        /// </para>
        /// <para>
        /// It declines, and the character takes the full path, whenever that path would do more than store a cell and
        /// advance: a pending wrap (the wrap itself stays there), insert mode, autowrap off, horizontal margins, a
        /// double-size row, text sizing, protection, an open hyperlink, a styled underline, prompt bookkeeping on the
        /// row, or a row that holds any side-table entry (the full path clears those cell by cell).
        /// </para>
        /// <para>
        /// A character followed by one outside ASCII is left to the full path too: the two may be one grapheme cluster
        /// (a combining mark, a variation selector), and segmentation has to see them together.
        /// </para>
        /// </remarks>
        private int TryWriteAsciiRun(ReadOnlySpan<char> text)
        {
            // The caller has checked that the first character is printable ASCII and is not followed by one outside ASCII.
            if (!BulkAsciiWrite) return 0;
            if (_isPendingWrap || _isAfterZwj || _textSizingBlocks != null || _currentHyperlink != null || _pendingIsolates.Text != null) return 0;
            if (_state.IsCharacterProtected || HasHorizontalMargins) return 0;
            if (!Modes.IsAutoWrapMode || Modes.IsInsertMode) return 0;

            int cursorRow = _cursorRow;
            int col = _cursorCol;
            int cols = Cols;
            if ((uint)cursorRow >= (uint)Rows || (uint)col >= (uint)cols) return 0;

            TerminalRow row = _viewport[cursorRow];
            if (row.Cells.Length != cols || row.LineSize != LineSize.SingleWidth) return 0;
            if (row.HasRowMetadata || row.PromptParts != null || row.PromptTextSpans != null) return 0;
            if (UnderlineForWrite != null) return 0;

            int room = Math.Min(text.Length, cols - col);
            int count = 1;
            while (count < room && IsPrintableAscii(text[count])) count++;
            if (count > 1 && count < text.Length && text[count] >= 0x80) count--;

            SyncPackedState();
            uint fg = _packedFg;
            uint bg = _packedBg;
            ushort flags = _packedFlags;
            Span<TerminalCell> cells = row.Cells.AsSpan(col, count);
            for (int i = 0; i < cells.Length; i++)
            {
                cells[i] = new TerminalCell(text[i], fg, bg, flags);
            }

            // What the per-character path leaves behind, for the whole run at once: each character notes its column
            // written and touches the revision once, and the cursor waits at the last column to wrap.
            row.NoteColumnsWritten(col + count);
            row.Revision += (uint)count;
            _lastCharCol = col + count - 1;
            _lastCharRow = cursorRow;
            _clickWriteStoredText = true;

            int next = col + count;
            if (next >= cols)
            {
                _isPendingWrap = true;
                next = cols - 1;
            }
            _cursorCol = next;
            if (next > _maxColThisRow) _maxColThisRow = next;
            _prevCursorCol = next;
            _prevCursorRow = cursorRow;
            return count;
        }

        private static bool IsPrintableAscii(char c) => (uint)(c - 0x20) <= 0x7E - 0x20;

        private void WriteContentCore(ReadOnlySpan<char> text)
        {
            FlushGrapheme(); // Ensure any single char buffered by WriteChar is handled
            if (_promptClickMode == PromptClickMode.Disabled)
            {
                WriteClusters(text);
                return;
            }

            // While a prompt is clickable its extent follows the text written after it. See
            // ExtendClickPromptForTextStoredSoFar for why that is kept up during the write and not only after it.
            long firstPromptRow = CaptureClickPosition(_cursorRow, 0).AbsoluteRow;
            (long outerFirstRow, bool outerStored) = (_clickWriteFirstRow, _clickWriteStoredText);
            _clickWriteFirstRow = firstPromptRow;
            _clickWriteStoredText = false;
            try
            {
                WriteClusters(text);
                if (_lastCharCol >= 0) ExtendClickPromptThroughRows(firstPromptRow, _lastCharRow, _lastCharCol + 1);
            }
            finally
            {
                // A sized block can write through here from inside a write: give the outer write its own back.
                (_clickWriteFirstRow, _clickWriteStoredText) = (outerFirstRow, outerStored);
            }
        }

        private void WriteClusters(ReadOnlySpan<char> text)
        {
            // Every printable character of all output comes through here, so the segmentation used
            // to dominate allocation: StringInfo.GetTextElementEnumerator boxes an enumerator and
            // GetTextElement() allocates a *string per grapheme* — for plain ASCII, one string per
            // character. Cat-ing a large file produced garbage on the order of gigabytes (#165).
            //
            // GetNextTextElementLength gives the same segmentation over a span without allocating,
            // and WriteGraphemeInternal now takes a span, so a string is only materialized when one
            // actually has to be stored (an extended-grapheme side-table entry).
            ReadOnlySpan<char> remaining = text;
            // The row a run was last refused on. Most of what refuses one stays as it is for the rest of this write or
            // of this row (a mode, the pen, what the row already holds), so the characters that follow on that row go
            // straight to the full path instead of asking again, each of them, and being refused again. Asking less
            // often than a run would be taken costs only the run.
            TerminalRow? refused = null;
            while (!remaining.IsEmpty)
            {
                // The length of the next cluster, with a fast path for ASCII that is exact rather than approximate:
                // every character that can extend a cluster (combining marks, variation selectors, ZWJ, regional
                // indicators, surrogates) is at U+0300 or above, so an ASCII character followed by another is always
                // a complete cluster on its own. That covers the overwhelming majority of terminal output without
                // consulting the segmentation tables at all.
                //
                // Only there can a run start, too: text outside ASCII fails the first comparison and pays for
                // nothing more than it did before there was a run to look for.
                int length;
                char first = remaining[0];
                if (first < 0x80 && (remaining.Length == 1 || remaining[1] < 0x80))
                {
                    if (IsPrintableAscii(first))
                    {
                        TerminalRow? cursorRow = (uint)_cursorRow < (uint)_viewport.Length ? _viewport[_cursorRow] : null;
                        if (!ReferenceEquals(cursorRow, refused))
                        {
                            int stored = TryWriteAsciiRun(remaining);
                            if (stored > 0)
                            {
                                remaining = remaining.Slice(stored);
                                continue;
                            }

                            refused = cursorRow;
                        }
                    }

                    length = 1;
                }
                else
                {
                    length = StringInfo.GetNextTextElementLength(remaining);
                }

                WriteGraphemeInternal(remaining.Slice(0, length));
                remaining = remaining.Slice(length);
            }
        }

        // Span, not string: WriteContentCore segments without allocating, and a string is only
        // materialized below where one has to be stored in a side table (#165).
        private void WriteGraphemeInternal(ReadOnlySpan<char> grapheme)
        {
            if (grapheme.IsEmpty) return;

            // Guard against lone surrogates from broken UTF-8 (e.g. Yazi on WSL via ConPTY).
            // EnumerateRunes().First() internally calls new Rune(char) which throws on surrogates.
            Rune firstRune;
            if (grapheme.Length == 1)
            {
                if (!Rune.TryCreate(grapheme[0], out firstRune))
                    firstRune = new Rune('?'); // Replace invalid with ? placeholder
            }
            else
            {
                // Was EnumerateRunes().FirstOrDefault(...), which boxed the struct enumerator via
                // LINQ once per multi-char grapheme (#165).
                if (Rune.DecodeFromUtf16(grapheme, out firstRune, out _) != System.Buffers.OperationStatus.Done)
                {
                    firstRune = new Rune('?');
                }
            }
            if (BidiIsolates.IsControl(firstRune.Value))
            {
                WriteIsolate((char)firstRune.Value);
                return;
            }

            string? pendingIsolates = IsolatesAtCursor();
            bool isZeroWidthComponent = UnicodeWidth.IsZeroWidthGraphemeComponent(firstRune);
            if (_textSizingBlocks != null && (isZeroWidthComponent || _isAfterZwj || UnicodeWidth.IsSingleRegionalIndicator(grapheme)) && TryAppendToSizedBlock(grapheme)) return;


            // ATTACHMENT LOGIC:

            // If it's a combining mark OR we just had a ZWJ, try to attach to the previous cell.
            // We allow this even if _lastCharCol is -1, as the look-back logic can find the base.
            bool attaches = isZeroWidthComponent || _isAfterZwj || UnicodeWidth.IsSingleRegionalIndicator(grapheme);
            // A resize can wrap a line between the last character and the cursor: the cursor is then at the start of
            // the next row of the line. The attachment is made from where the cursor would stand after that
            // character, and the cursor returns to its place afterwards.
            int cursorRowBeforeAttach = _cursorRow, cursorColBeforeAttach = _cursorCol;
            bool pendingWrapBeforeAttach = _isPendingWrap;
            bool attachAcrossWrap = attaches && _cursorRow != _lastCharRow && LastCharRowWrapsIntoCursorRowNoLock();
            if (attachAcrossWrap)
            {
                _cursorRow = _lastCharRow;
                _cursorCol = Math.Min(_lastCharCol + 1, Cols - 1);
                _isPendingWrap = false;
            }
            bool mayAttachToPrevious = _cursorRow == _lastCharRow && attaches;
            bool attachedGrapheme = false;

            try
            {
                if (mayAttachToPrevious)
                {
                    int attachCol = -1;

                    // 1. Try sequential marker first
                    if (_lastCharCol >= 0 && _cursorCol >= _lastCharCol && _cursorCol <= _lastCharCol + 8)
                    {
                        // Verify if this is a suitable base for skin tones (look back for a non-space)
                        int searchCol = Math.Min(_cursorCol, Cols - 1);
                        while (searchCol >= 0)
                        {
                            var target = _viewport[_cursorRow].Cells[searchCol];

                            if (target.IsWideContinuation || _viewport[_cursorRow].GetTextSizing(searchCol) != null) { searchCol--; continue; }
                            if (target.HasExtendedText || (target.Character != ' ' && target.Character != '\0'))
                            {
                                attachCol = searchCol;
                                break;
                            }
                            searchCol--;
                            if (searchCol < _lastCharCol - 4) break; // Don't look too far back
                        }
                    }

                    // 2. Look-back fallback (only if sequential marker didn't find anything)
                    if (attachCol < 0 && _cursorCol > 0)
                    {
                        var prev = _viewport[_cursorRow].Cells[_cursorCol - 1];
                        if (prev.IsWideContinuation && _cursorCol > 1)
                        {
                            attachCol = _cursorCol - 2;
                        }
                        else if (prev.HasExtendedText || (prev.Character != ' ' && prev.Character != '\0'))
                        {
                            attachCol = _cursorCol - 1;
                        }
                    }

                    // Sized attachments must update their immutable block and every piece together.
                    if (attachCol >= 0 && _viewport[_cursorRow].GetTextSizing(attachCol) == null)
                    {
                        var row = _viewport[_cursorRow];
                        ref var cell = ref row.Cells[attachCol];
                        if (!cell.IsWideContinuation)
                        {
                            string existing = row.GetExtendedText(attachCol) ?? cell.Character.ToString();
                            if (!UnicodeWidth.ShouldAttachToPrevious(BidiIsolates.Remove(existing), grapheme, _isAfterZwj))
                            {
                                goto NormalWrite;
                            }

                            // Concatenation has to allocate here regardless: the merged cluster is stored
                            // in the side table. string.Concat(span, span) avoids the interim allocation
                            // an implicit ToString() would add.
                            int suffix = existing.AsSpan().LastIndexOfAnyExcept(BidiIsolates.Pop) + 1;
                            string merged = string.Concat(existing.AsSpan(0, suffix), grapheme, existing.AsSpan(suffix));
                            row.SetExtendedText(attachCol, merged);
                            cell.HasExtendedText = true;
                            cell.IsDirty = true; // Force redraw
                            row.TouchRevision();

                            // Re-evaluate width of the merged cluster
                            int newWidth = GetGraphemeWidth(merged);
                            row.NoteGlyphWritten(attachCol, Math.Min(Cols, attachCol + Math.Max(1, newWidth)), extendsGlyph: true);

                            // ALWAYS enforce wide flag and continuation for width >= 2
                            if (newWidth >= 2)
                            {
                                cell.IsWide = true;
                                // At the last column the row holds (the page's, or a double-size row's half) there is no
                                // cell for the second half: the glyph stays wide without one, on either kind of row.
                                if (attachCol + 1 <= CursorRowLastColumnNoLock)
                                {
                                    // Width expansion overwrites the adjacent cell; retire its whole sized rectangle first.
                                    int absoluteRow = TextSizingAbsoluteRow(_cursorRow);
                                    EraseTextSizingRange(attachCol + 1, attachCol + 2, absoluteRow, absoluteRow + 1);
                                    // Ensure next cell is a continuation
                                    ref var nextCell = ref row.Cells[attachCol + 1];
                                    bool expandedIntoNextCell = false;
                                    if (!nextCell.IsWideContinuation)
                                    {
                                        SyncPackedState();
                                        nextCell = new TerminalCell(' ', _packedFg, _packedBg, (ushort)(_packedFlags | (ushort)TerminalCellFlags.WideContinuation));
                                        row.SetExtendedText(attachCol + 1, null); // Ensure no old text remains
                                        row.SetHyperlink(attachCol + 1, row.GetHyperlink(attachCol));
                                        row.SetUnderline(attachCol + 1, UnderlineForWrite); // the continuation takes the pen's flags
                                        expandedIntoNextCell = true;
                                    }

                                    // If the cursor was waiting at the next cell, and we just expanded into it, push the cursor forward.
                                    if (expandedIntoNextCell && _cursorCol == attachCol + 1)
                                    {
                                        _cursorCol++;
                                        if (_cursorCol > Cols) _cursorCol = Cols;
                                        // On a double-size row the glyph now fills the row's last column: the cursor waits
                                        // there to wrap, as it would had the glyph arrived wide in one piece.
                                        int doubleRowLast = CursorRowLastColumnNoLock;
                                        if (doubleRowLast < Cols - 1 && _cursorCol > doubleRowLast)
                                        {
                                            _cursorCol = doubleRowLast;
                                            _isPendingWrap = Modes.IsAutoWrapMode;
                                        }
                                    }
                                }
                            }
                        }


                        _isAfterZwj = EndsWithZwj(grapheme);
                        Invalidate();
                        attachedGrapheme = true;
                        return; // CRITICAL: Stop here, don't write again to current cursor
                    }
                } // End of attachment attempt logic
            }
            finally
            {
                if (attachAcrossWrap)
                {
                    _cursorRow = cursorRowBeforeAttach;
                    _cursorCol = cursorColBeforeAttach;
                    _isPendingWrap = pendingWrapBeforeAttach;
                }
                if (attachedGrapheme && pendingIsolates != null) RestorePendingBidiIsolates(pendingIsolates);
            }

            // NORMAL WRITE LOGIC:
        NormalWrite:
            // With no eligible preceding base, a mark on a sized cell extends that rectangle.
            if (isZeroWidthComponent && _textSizingBlocks != null && TryAppendToSizedBlockAtColumn(_cursorCol, grapheme)) return;
            int width = GetGraphemeWidth(grapheme);
            string? isolatePrefix = width > 0 ? pendingIsolates : null;
            _pendingIsolates = default;
            if (isolatePrefix != null) _mayHaveBidiIsolates = true;

            // Handle Pending Wrap State (M1.3)
            DropStalePendingWrapNoLock();
            // With horizontal margins a wrap returns to the left margin, and the wrapped text is not one reflowable line: no soft-wrap mark.
            if (_isPendingWrap && !isZeroWidthComponent && !_isAfterZwj && FollowDoubleHeightWrapNoLock())
            {
                _isPendingWrap = false;
            }
            else if (_isPendingWrap && !isZeroWidthComponent && !_isAfterZwj)
            {
                if (_cursorRow >= 0 && _cursorRow < Rows && !HasHorizontalMargins && _viewport[_cursorRow].LineSize == LineSize.SingleWidth) _viewport[_cursorRow].SetSoftWrap(Cols);
                _cursorCol = LeftMargin;
                AdvanceCursorRowForLineFeed();
                _isPendingWrap = false;
            }

            // A vertical move keeps the column, so the cursor can arrive right of a double-size row's last column:
            // the character lands on that last column, as it would at the right edge of any row.
            SnapCursorToLineSizeNoLock();

            // The right edge is the right margin, or the last column once the cursor is right of the right margin.
            int rightEdge = RightEdgeForCursorNoLock;

            // Handle auto-wrap
            if (Modes.IsAutoWrapMode)
            {
                if (_cursorCol + width > rightEdge + 1)
                {
                    // A double-size row is one physical line of its own: a wrap out of it leaves no soft-wrap mark.
                    if (_cursorRow >= 0 && _cursorRow < Rows && !HasHorizontalMargins && _viewport[_cursorRow].LineSize == LineSize.SingleWidth) _viewport[_cursorRow].SetSoftWrap(_cursorCol);
                    if (!FollowDoubleHeightWrapNoLock())
                    {
                        _cursorCol = LeftMargin;
                        AdvanceCursorRowForLineFeed();
                    }
                    _isPendingWrap = false;
                    rightEdge = RightEdgeForCursorNoLock;
                }
            }
            else
            {
                // Clamp to the edge. A character wider than the whole row (wide in a 1-column terminal)
                // starts at column 0 and loses its continuation, as on the autowrap path.
                if (_cursorCol + width > rightEdge + 1) _cursorCol = Math.Max(0, rightEdge + 1 - width);
            }

            if (_textSizingBlocks != null) FindTextSizingWritePosition(Math.Max(1, width));

            // Write to buffer
            if (_cursorRow >= 0 && _cursorRow < Rows && _cursorCol >= 0 && _cursorCol < Cols)
            {
                var row = _viewport[_cursorRow];
                if (Modes.IsInsertMode || _textSizingBlocks != null)
                {
                    var initial = row.PromptParts?.InitialPaint;
                    if (Modes.IsInsertMode) InsertCharactersInternal(width);
                    else
                    {
                        int absolute = TextSizingAbsoluteRow(_cursorRow);
                        EraseTextSizingRange(_cursorCol, _cursorCol + Math.Max(1, width), absolute, absolute + 1);
                    }
                    RestoreInitialPaintAfterCellPreparation(row, initial);
                }
                row.NoteGlyphWritten(_cursorCol, Math.Min(Cols, _cursorCol + Math.Max(1, width)));

                SyncPackedState();

                // Protection is only touched when the pen protects or the row already holds records: plain output pays one null check.
                bool tracksProtection = _state.IsCharacterProtected || row.HasProtectionEntries;

                // Clear continuations and old extended text
                for (int i = 0; i < width && _cursorCol + i < Cols; i++)
                {
                    row.Cells[_cursorCol + i] = new TerminalCell(' ', _packedFg, _packedBg, _packedFlags);
                    row.SetExtendedText(_cursorCol + i, null);
                    row.SetHyperlink(_cursorCol + i, null);
                    row.SetUnderline(_cursorCol + i, null);
                    if (tracksProtection) row.SetProtected(_cursorCol + i, false);
                }

                ushort flags = _packedFlags;
                if (width >= 2) flags |= (ushort)TerminalCellFlags.Wide;
                if (isolatePrefix != null || grapheme.Length > 1 || char.IsSurrogate(grapheme[0])) flags |= (ushort)TerminalCellFlags.HasExtendedText;

                row.Cells[_cursorCol] = new TerminalCell(grapheme[0], _packedFg, _packedBg, flags);
                if ((flags & (ushort)TerminalCellFlags.HasExtendedText) != 0)
                {
                    row.SetExtendedText(_cursorCol, string.Concat(isolatePrefix, grapheme));
                }
                row.SetHyperlink(_cursorCol, _currentHyperlink);
                row.SetUnderline(_cursorCol, UnderlineForGrapheme(grapheme));
                if (tracksProtection) row.SetProtected(_cursorCol, _state.IsCharacterProtected); // a wide glyph's protection lives on its anchor

                if (width >= 2 && _cursorCol + 1 < Cols)
                {
                    int maxCont = Math.Min(width, Cols - _cursorCol);
                    for (int i = 1; i < maxCont; i++)
                    {
                        row.Cells[_cursorCol + i] = new TerminalCell(' ', _packedFg, _packedBg, (ushort)(_packedFlags | (ushort)TerminalCellFlags.WideContinuation));
                        row.SetExtendedText(_cursorCol + i, null);
                        row.SetHyperlink(_cursorCol + i, _currentHyperlink);
                        row.SetUnderline(_cursorCol + i, UnderlineForWrite);
                    }
                }

                row.TouchRevision();
                _lastCharCol = _cursorCol;
                _lastCharRow = _cursorRow;
                _clickWriteStoredText = true;
                _cursorCol += width;
            }

            // Update Pending Wrap State
            if (Modes.IsAutoWrapMode && _cursorCol > rightEdge)
            {
                _isPendingWrap = true;
                _cursorCol = rightEdge;
            }
            if (!Modes.IsAutoWrapMode && _cursorCol > rightEdge)
            {
                _cursorCol = rightEdge;
            }

            if (width == 0 && pendingIsolates != null) RestorePendingBidiIsolates(pendingIsolates);
            if (_cursorCol > _maxColThisRow) _maxColThisRow = _cursorCol;
            _prevCursorCol = _cursorCol;
            _prevCursorRow = _cursorRow;
            this._isAfterZwj = EndsWithZwj(grapheme);
        }

        private void AdvanceCursorRowForLineFeed()
        {
            if (_cursorRow >= ScrollTop && _cursorRow == ScrollBottom)
            {
                // With horizontal margins only a cursor between them scrolls the region; outside them it stays at the bottom margin.
                if (CursorInHorizontalMarginsNoLock) ScrollUpInternal();
                _cursorRow = ScrollBottom;
                return;
            }

            _cursorRow = Math.Min(_cursorRow + 1, Rows - 1);
        }

        /// <summary>
        /// Whether <paramref name="grapheme"/> ends on a ZWJ (U+200D), and so ended <em>expecting a
        /// continuation</em> — the question <c>_isAfterZwj</c> is asked to answer.
        /// </summary>
        /// <remarks>
        /// #236: this used to return true for a ZWJ <em>anywhere</em> in the cluster, and the comment
        /// claimed that as deliberate. But a *completed* ZWJ sequence contains ZWJ without ending on
        /// one, so the flag stayed set and the next grapheme — any grapheme — attached to it. Printing
        /// a family emoji followed by a space merged the space into the family.
        ///
        /// The flag has to stay true for an incomplete sequence: grapheme segmentation keeps a
        /// trailing ZWJ attached to its base (GB9), so a PTY read that ends mid-join hands the write
        /// path a cluster like "man + ZWJ" and the emoji completing it arrives in the next read.
        ///
        /// Testing the last <c>char</c> is exact rather than a shortcut: U+200D is in the BMP and is
        /// not a surrogate, so it can only ever be a whole trailing rune, never the tail half of an
        /// astral one.
        /// </remarks>
        private static bool EndsWithZwj(ReadOnlySpan<char> grapheme)
        {
            return !grapheme.IsEmpty && grapheme[^1] == '\u200D';
        }

        /// <summary>
        /// Scrolls the viewport up by one line.
        /// Respects the scrolling region (ScrollTop/ScrollBottom).
        /// Only adds to scrollback if scrolling the entire screen.
        /// </summary>
        public void ScrollUp()
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                ScrollUpInternal();
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
            Invalidate(); // Notify outside lock (optional, Invalidate delegates)
        }

        /// <summary>
        /// Moves active rows and images, retaining main history and applying canonical crop only to actual regional or eviction loss.
        /// </summary>
        private void ScrollUpInternal()
        {
            // Horizontal margins scroll only the band between them, never into scrollback.
            if (HasHorizontalMargins)
            {
                ScrollBandNoLock(ScrollTop, ScrollBottom, LeftMargin, RightMargin, 1, up: true, ActiveBlankCell());
                return;
            }

            // Check if we are scrolling the explicit region or full screen
            bool isFullScreenScroll = (ScrollTop == 0 && ScrollBottom == Rows - 1);

            if (!isFullScreenScroll || _isAltScreen)
            {
                InvalidateClickPromptInRows(ScrollTop, ScrollBottom);
                int top = TextSizingAbsoluteRow(ScrollTop);
                int bottom = TextSizingAbsoluteRow(ScrollBottom + 1);
                EraseTextSizingAcrossBoundary(top);
                EraseTextSizingAcrossBoundary(bottom);
                EraseTextSizingRange(0, Cols, top, top + 1);
            }

            // 1. If full screen and main screen, add to scrollback
            if (isFullScreenScroll && !_isAltScreen)
            {
                long prevEvicted = _scrollback.TotalRowsEvicted;

                // This copies the cell array into the page-based store;
                // No TerminalRow object is stored in scrollback anymore.
                var evictingRow = _viewport[0];
                _scrollback.AppendRow(evictingRow);


                long newlyEvicted = _scrollback.TotalRowsEvicted - prevEvicted;

                // If we evicted rows (pages), all following rows shifted down in absolute index
                // So we must decrement CellY for ALL images by the number of evicted rows.
                if (newlyEvicted > 0)
                {
                    for (int i = _images.Count - 1; i >= 0; i--)
                    {
                        var img = _images[i];
                        // Eviction shifts the MAIN-screen absolute coordinate space only;
                        // alt-screen images are viewport-relative and must not move.
                        if (img.IsAltScreenImage) continue;

                        int delta = newlyEvicted > int.MaxValue ? int.MaxValue : (int)newlyEvicted;
                        img.CellY -= delta;
                        // If the image's entire area is now before the new index 0, prune it.
                        if (DiscardImageBeforeOrigin(img))
                        {
                            RetireImage(img);
                            _images.RemoveAt(i);
                        }
                    }
                }
            }
            else
            {
                // Regional scroll-up or Alternate screen scroll (no scrollback growth)
                // Images that are partially or fully in the region need to be shifted UP (CellY--)
                int absTop = _isAltScreen ? ScrollTop : (_scrollback.Count + ScrollTop);
                int absBottom = _isAltScreen ? ScrollBottom : (_scrollback.Count + ScrollBottom);

                for (int i = _images.Count - 1; i >= 0; i--)
                {
                    var img = _images[i];
                    // Scroll only moves images of the ACTIVE screen: coordinates of the
                    // inactive screen live in a different space (absolute vs viewport-
                    // relative) and would be corrupted by this shift.
                    if (img.IsAltScreenImage != _isAltScreen) continue;

                    // If image overlaps with the scrolling region, it moves.
                    // Accurate overlap: Ends after top AND Starts before bottom.
                    if (img.IsSticky && ImageOverlapsRows(img, absTop, absBottom + 1))
                    {
                        img.CellY--;
                        if (ClipSixelImage(img, absTop, absBottom))
                        {
                            RetireImage(img);
                            _images.RemoveAt(i);
                            continue;
                        }

                        // If image moved entirely above the region (and it was a regional scroll),
                        // we might prune it if it's no longer visible in the region.
                        // However, standard sticky images just move. Pruning only on MaxHistory is safer.
                        if (img.CellY + img.CellHeight <= absTop && !isFullScreenScroll)
                        {
                            // Optional: _images.RemoveAt(i); 
                        }
                    }
                }
            }

            // 2. Shift rows up within the region
            for (int i = ScrollTop; i < ScrollBottom; i++)
            {
                _viewport[i] = _viewport[i + 1];
            }

            // 3. Create new blank line at the bottom of the region: a new row, with an Id of its own.
            _viewport[ScrollBottom] = new TerminalRow(Cols, ActiveBlankCell());

            // A move is not an edit (#657): the rows keep their revisions. What is keyed by viewport index - the
            // snapshot's row-cell cache, the dirty tracking - also keys by row Id, so a row that arrives at an index is
            // redrawn there; and the row-picture cache, keyed by (Id, revision), replays the moved row's picture at
            // its new y. Touching every row here made all of them miss, every frame output scrolled.
        }

        /// <summary>
        /// Scrolls the viewport down by one line.
        /// Respects the scrolling region (ScrollTop/ScrollBottom).
        /// Lines scrolled off the bottom are lost.
        /// </summary>
        public void ScrollDown()
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                ScrollDownInternal(ActiveBlankCell());
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
            Invalidate();
        }

        /// <summary>
        /// Moves the active region downward; discarded native source pixels stay clipped when the stream later reverses direction.
        /// </summary>
        private void ScrollDownInternal(TerminalCell blank)
        {
            if (HasHorizontalMargins)
            {
                ScrollBandNoLock(ScrollTop, ScrollBottom, LeftMargin, RightMargin, 1, up: false, blank);
                return;
            }

            InvalidateClickPromptInRows(ScrollTop, ScrollBottom);
            int sizedTop = TextSizingAbsoluteRow(ScrollTop);
            int sizedBottom = TextSizingAbsoluteRow(ScrollBottom + 1);
            EraseTextSizingAcrossBoundary(sizedTop);
            EraseTextSizingAcrossBoundary(sizedBottom);
            EraseTextSizingRange(0, Cols, sizedBottom - 1, sizedBottom);
            ScrollImagesDownNoLock();

            // Shift rows down within the region
            for (int i = ScrollBottom; i > ScrollTop; i--)
            {
                _viewport[i] = _viewport[i - 1];
            }

            // Create new blank line at the top of the region
            _viewport[ScrollTop] = new TerminalRow(Cols, blank);

            // Moved rows keep their revisions, as in ScrollUpInternal (#657).
        }

        private void ScrollImagesDownNoLock()
        {
            // Update images: Shift images in the region DOWN (CellY++)
            int absTop = _isAltScreen ? ScrollTop : (_scrollback.Count + ScrollTop);
            int absBottom = _isAltScreen ? ScrollBottom : (_scrollback.Count + ScrollBottom);

            for (int i = _images.Count - 1; i >= 0; i--)
            {
                var img = _images[i];
                // Only the active screen's images move (see ScrollUpInternal).
                if (img.IsAltScreenImage != _isAltScreen) continue;

                // If image overlaps with the scrolling region, it moves.
                if (!img.IsSticky || !ImageOverlapsDownScrollRegion(img, absTop, absBottom)) continue;
                img.CellY++;
                bool clipped = ClipSixelImage(img, absTop, absBottom);
                if (clipped || img.CellY > absBottom)
                {
                    RetireImage(img);
                    _images.RemoveAt(i);
                }
            }
        }

        private bool ImageOverlapsDownScrollRegion(TerminalImage image, int top, int bottom) =>
            image.NativeRaster is null
                ? image.CellY + image.CellHeight > top && image.CellY < bottom
                : ImageOverlapsRows(image, top, bottom + 1);

        public void InsertCharacters(int count)
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                InsertCharactersInternal(count);
            }
            finally
            {
                ExitWriteLockIfNeeded(Lock, lockTaken);
            }
            Invalidate();
        }

        private void InsertCharactersInternal(int count)
        {
            // Lock must be held by caller
            if (_cursorRow < 0 || _cursorRow >= Rows) return;
            // With horizontal margins ICH acts only between them, from the cursor to the right margin.
            if (!CursorInHorizontalMarginsNoLock) return;
            SnapCursorToLineSizeNoLock();
            int edge = Math.Min(RightMargin, CursorRowLastColumnNoLock) + 1;
            var empty = new TerminalCell(' ', CurrentForeground, CurrentBackground, false, false, IsDefaultForeground, IsDefaultBackground, false, CurrentFgIndex, CurrentBgIndex, false, false, false, false, false, false);

            int endCol = Math.Min(_cursorCol + count, edge);
            var row = _viewport[_cursorRow];
            if (edge < Cols)
            {
                EraseTextSizingRange(_cursorCol, edge, TextSizingAbsoluteRow(_cursorRow), TextSizingAbsoluteRow(_cursorRow) + 1);
                RetireWideAcross(row, edge, empty); // a glyph straddling the right margin would leave a half behind
            }
            else
            {
                EraseTextSizingForShift(insert: true, Math.Max(0, endCol - _cursorCol));
            }
            row.WrappedColumns = null;
            row.NoteColumnShift(_cursorCol, edge, endCol - _cursorCol, _promptClickMode != PromptClickMode.Disabled);

            // A glyph pushed against the right edge loses its continuation off the end; its anchor must not stay protected there.
            // (A glyph that is already an edge anchor keeps its record: nothing was cut.)
            bool edgeCut = edge - 1 - count >= _cursorCol && row.Cells[edge - 1 - count].IsWide;
            // Shift characters to right
            // Start from end, move char at (c - count) to c
            for (int c = edge - 1; c >= endCol; c--)
            {
                row.Cells[c] = row.Cells[c - count];
            }

            // The extended-grapheme and hyperlink side tables are keyed by column, so they have to
            // move with the cells they describe — otherwise a cell keeps HasExtendedText while its
            // string stays behind at the old column (#164). Insert mode reaches this per printable
            // character, hence the HasRowMetadata guard.
            if (row.HasRowMetadata) row.ShiftRowMetadata(_cursorCol, count, Cols, edge);
            if (edgeCut) row.SetProtected(edge - 1, false);
            // Inside a right margin the cut glyph's anchor would sit beside cells it does not own: retire it.
            if (edgeCut && edge < Cols) BlankCell(row, edge - 1, empty);

            for (int c = _cursorCol; c < endCol; c++)
            {
                row.Cells[c] = empty;
            }
            row.TouchRevision();
            if (endCol > _cursorCol) UpdateClickPromptAfterRowEdit(_cursorRow);
        }

        public void DeleteCharacters(int count)
        {
            bool lockTaken = EnterWriteLockIfNeeded();
            try
            {
                DeleteCharactersInternal(count);
            }
            finally { ExitWriteLockIfNeeded(Lock, lockTaken); }
            Invalidate();
        }

        private void DeleteCharactersInternal(int count)
        {
            if (_cursorRow < 0 || _cursorRow >= Rows) return;
            // With horizontal margins DCH acts only between them; blanks enter at the right margin.
            if (!CursorInHorizontalMarginsNoLock) return;
            SnapCursorToLineSizeNoLock();
            int edge = Math.Min(RightMargin, CursorRowLastColumnNoLock) + 1;

            // Clamp to the columns available from the cursor. Without this, a count larger than
            // the line width (e.g. CSI 9999 P, or the parser's max parameter) makes endCol go
            // negative and the fill loop below index Cells[-n] → IndexOutOfRangeException.
            int maxDeletable = edge - _cursorCol;
            if (maxDeletable <= 0) return;
            if (count > maxDeletable) count = maxDeletable;

            int endCol = edge - count;
            var empty = new TerminalCell(' ', CurrentForeground, CurrentBackground, false, false, IsDefaultForeground, IsDefaultBackground, false, CurrentFgIndex, CurrentBgIndex);
            var row = _viewport[_cursorRow];
            if (edge < Cols)
            {
                EraseTextSizingRange(_cursorCol, edge, TextSizingAbsoluteRow(_cursorRow), TextSizingAbsoluteRow(_cursorRow) + 1);
                RetireWideAcross(row, edge, empty); // a glyph straddling the right margin would leave a half behind
            }
            else
            {
                EraseTextSizingForShift(insert: false, count);
            }
            // Deleting a continuation leaves its anchor beside whatever shifts in next, which could be another glyph's continuation:
            // the anchor's record must go with the half that is deleted, or the two would read as one protected glyph.
            if (_cursorCol > 0 && row.Cells[_cursorCol].IsWideContinuation && row.Cells[_cursorCol - 1].IsWide) row.SetProtected(_cursorCol - 1, false);
            row.WrappedColumns = null;
            row.NoteColumnShift(_cursorCol, edge, -count, _promptClickMode != PromptClickMode.Disabled);

            // Shift characters to left
            for (int c = _cursorCol; c < endCol; c++)
            {
                row.Cells[c] = row.Cells[c + count];
            }

            // Side tables follow the cells (#164). Entries in the deleted range are dropped; the
            // blanked tail columns end up with no entries, matching the empty cells written below.
            if (row.HasRowMetadata) row.ShiftRowMetadata(_cursorCol, -count, Cols, edge);

            // Update images on this row: shift those to the right of cursor left
            int absY = _isAltScreen ? _cursorRow : (_scrollback.Count + _cursorRow);
            for (int i = _images.Count - 1; i >= 0; i--)
            {
                var img = _images[i];
                // Only the active screen's images move (see ScrollUpInternal).
                if (img.IsAltScreenImage != _isAltScreen) continue;

                if (img.IsSticky && img.CellY == absY && img.CellX >= _cursorCol && img.CellX < edge)
                {
                    img.CellX -= count;
                    if (img.CellX < _cursorCol)
                    {
                        // If it shifted but still starts before cursor? 
                        // Actually, it should probably be removed if its original range was partially deleted.
                        // But for simplicity, if it moves left of cursor, we let it stay or part-clip it.
                        // Most terminals don't handle this perfectly. Let's just shift it.
                    }
                }
            }

            // Fill gap at end with empty cells
            for (int c = endCol; c < edge; c++)
            {
                row.Cells[c] = empty;
            }
            row.TouchRevision();
            if (count > 0) UpdateClickPromptAfterRowEdit(_cursorRow);
        }
    }
}
