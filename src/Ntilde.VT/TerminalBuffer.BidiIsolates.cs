using System;
using System.Collections.Generic;
using System.Linq;
using Ntilde.VT.Storage;

namespace Ntilde.VT;

public partial class TerminalBuffer
{
    // Initiators belong to the next cell, even when it triggers a pending wrap.
    // Keep an incomplete UTF-8/ANSI write chunk from determining which cell owns them.
    private (long RowId, uint Revision, int Column, bool PendingWrap, string? Text) _pendingIsolates;
    private bool _mayHaveBidiIsolates;

    private string? IsolatesAtCursor()
    {
        var pending = _pendingIsolates;
        if (pending.Text is null || (uint)_cursorRow >= (uint)_viewport.Length) return null;
        var row = _viewport[_cursorRow];
        return pending.RowId == row.Id && pending.Revision == row.Revision && pending.Column == _cursorCol
            && pending.PendingWrap == _isPendingWrap ? pending.Text : null;
    }

    private void RestorePendingBidiIsolates(string? prefix)
    {
        _pendingIsolates = default;
        if (!BidiIsolates.IsValidPrefix(prefix))
            return;
        var row = _viewport[_cursorRow];
        _pendingIsolates = (row.Id, row.Revision, _cursorCol, _isPendingWrap, prefix);
    }

    private void WriteIsolate(char control)
    {
        if ((uint)_cursorRow >= (uint)_viewport.Length) return;
        var row = _viewport[_cursorRow];
        string? pending = IsolatesAtCursor();
        if (control != BidiIsolates.Pop)
        {
            // UAX #9 limits explicit nesting to 125 levels.
            if (pending is null || pending.Length < 125)
                _pendingIsolates = (row.Id, row.Revision, _cursorCol, _isPendingWrap, pending + control);
            return;
        }

        if (pending is { Length: > 0 })
        {
            // An empty isolate has no display effect.
            _pendingIsolates.Text = pending.Length == 1 ? null : pending[..^1];
            return;
        }

        AppendIsolateEnd(row);
    }

    private void AppendIsolateEnd(TerminalRow row)
    {
        // A PDI closes at the preceding cell boundary, including the right edge
        // when autowrap is waiting for the next visible character.
        int col = _isPendingWrap ? _cursorCol : _cursorCol - 1;
        if ((uint)col >= (uint)row.Cells.Length) return;
        while (col > 0 && row.Cells[col].IsWideContinuation) col--;
        if (col >= row.WrittenColumns || row.GetTextSizing(col) != null) return;
        _mayHaveBidiIsolates = true;
        var cell = row.Cells[col];
        string previous = row.GetExtendedText(col) ?? cell.Character.ToString();
        // Repeated unmatched PDIs are inert and must not grow a cell without bound.
        if (previous.Length > 125 && previous.AsSpan(^125..).IndexOfAnyExcept(BidiIsolates.Pop) < 0) return;
        cell.Flags |= (ushort)TerminalCellFlags.HasExtendedText;
        row.Cells[col] = cell;
        row.SetExtendedText(col, previous + BidiIsolates.Pop);
        row.TouchRevision();
    }

    private static bool HasStoredIsolates(Dictionary<int, string>? texts) =>
        texts?.Values.Any(static text => BidiIsolates.Contains(text)) == true;

    private SmallMap<string>? TextMapAtAbsoluteRow(int absRow) =>
        !_isAltScreen && absRow < _scrollback.Count ? _scrollback.GetExtendedTextMap(absRow)
            : GetRowAbsolute(absRow)?.GetExtendedTextMap();

    private string? BidiIsolatesBeforeRow(int absRow)
    {
        if (!_mayHaveBidiIsolates) return null;
        int first = absRow;
        while (first > 0 && IsRowWrappedAbsolute(first - 1)) first--;
        string? prefix = first == 0 && !_isAltScreen ? _scrollback.BidiPrefixForLineSize(GetLineSizeAbsolute(0)) : null;
        for (int current = first; current < absRow; current++) prefix = BidiIsolatesAfterRow(current, prefix);
        return prefix;
    }

    private string? BidiIsolatesAfterRow(int absRow, string? prefix) =>
        _mayHaveBidiIsolates && IsRowWrappedAbsolute(absRow)
            ? BidiIsolates.AdvanceWrappedPrefix(TextMapAtAbsoluteRow(absRow), prefix) : null;

    private string? BidiPrefixBeforeRetainedHistory(int firstRetained, LineSize firstRetainedSize)
    {
        if (!_mayHaveBidiIsolates) return null;
        int first = firstRetained;
        while (first > 0 && _scrollback.IsRowWrapped(first - 1) && _scrollback.GetLineSize(first - 1) == firstRetainedSize)
            first--;
        string? prefix = first == 0 ? _scrollback.BidiPrefixForLineSize(firstRetainedSize) : null;
        for (int row = first; row < firstRetained; row++)
            prefix = BidiIsolates.AdvanceWrappedPrefix(_scrollback.GetExtendedTextMap(row), prefix);
        return prefix;
    }

    private RenderRowSnapshot MarkBidiIsolates(RenderRowSnapshot row, string? prefix, bool includeUnmarked)
    {
        if (row.RowId == 0 || (!_mayHaveBidiIsolates && !includeUnmarked)) return row;
        row.BidiIsolatePrefix = prefix;
        row.HasBidiIsolates = _mayHaveBidiIsolates && (prefix != null || BidiIsolates.HasInMap(TextMapAtAbsoluteRow(row.AbsRow)));
        int logicalCols = ColumnsForLineSize(row.LineSize, Cols);
        if (logicalCols > row.Cols && (row.HasBidiIsolates || includeUnmarked))
            row.BidiLayoutCells = ReadBidiLayoutCells(row.AbsRow, logicalCols);
        return row;
    }

    private RenderCellSnapshot[] ReadBidiLayoutCells(int absRow, int columns)
    {
        if (!_isAltScreen && absRow < _scrollback.Count)
            return BuildPagedRenderRowCells_NoLock(absRow, columns, out _);
        return GetRowSnapshot(absRow, columns).Cells;
    }

    /// <summary>Capture the same marked row used by the renderer for a pointer hit test.</summary>
    public bool TryGetBidiRowSnapshot(int absRow, int columns, out RenderRowSnapshot snapshot, bool includeUnmarked = false)
    {
        bool lockTaken = EnterReadLockIfNeeded();
        try
        {
            snapshot = default;
            if ((uint)absRow >= (uint)TotalLines || columns <= 0) return false;
            string? prefix = BidiIsolatesBeforeRow(absRow);
            bool hasIsolates = _mayHaveBidiIsolates && (prefix != null || BidiIsolates.HasInMap(TextMapAtAbsoluteRow(absRow)));
            if (!hasIsolates && !includeUnmarked) return false;
            if (!_isAltScreen && absRow < _scrollback.Count)
            {
                snapshot = new RenderRowSnapshot
                {
                    AbsRow = absRow,
                    Cols = columns,
                    BufferCols = Cols,
                    LineSize = _scrollback.GetLineSize(absRow),
                    RowId = PagedRowId_NoLock(absRow),
                    Revision = PagedRenderRevision,
                    Cells = BuildPagedRenderRowCells_NoLock(absRow, columns, out bool containsBlink),
                    ContainsBlink = containsBlink,
                };
            }
            else snapshot = GetRowSnapshot(absRow, columns);
            snapshot.BufferCols = Cols;
            snapshot.HasBidiIsolates = hasIsolates;
            snapshot.BidiIsolatePrefix = prefix;
            return true;
        }
        finally
        {
            if (lockTaken) Lock.ExitReadLock();
        }
    }
}
