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
        if (prefix is not { Length: > 0 and <= 125 } || prefix.AsSpan().ContainsAnyExceptInRange('\u2066', '\u2068'))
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

    private static bool HasIsolates(SmallMap<string>? texts) =>
        texts?.AnyKey(texts, static (map, col) => map.TryGet(col, out var text) && BidiIsolates.Contains(text)) == true;

    private string? BidiIsolatesBeforeRow(int absRow)
    {
        if (!_mayHaveBidiIsolates) return null;
        int first = absRow;
        while (first > 0 && IsRowWrappedAbsolute(first - 1)) first--;
        string? prefix = null;
        for (int current = first; current < absRow; current++) prefix = BidiIsolatesAfterRow(current, prefix);
        return prefix;
    }

    private string? BidiIsolatesAfterRow(int absRow, string? prefix)
    {
        if (!_mayHaveBidiIsolates || !IsRowWrappedAbsolute(absRow)) return null;
        var texts = TextMapAtAbsoluteRow(absRow);
        if (texts == null || !HasIsolates(texts)) return prefix;

        var ordered = new List<KeyValuePair<int, string>>(texts.Count);
        texts.CopyTo(ordered);
        ordered.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        Span<char> stack = stackalloc char[125];
        prefix.AsSpan().CopyTo(stack);
        int depth = prefix?.Length ?? 0;
        int overflow = 0;
        foreach (var cell in ordered) ApplyIsolateControls(cell.Value, stack, ref depth, ref overflow);
        return depth == 0 ? null : new string(stack[..depth]);
    }

    private static void ApplyIsolateControls(string text, Span<char> stack, ref int depth, ref int overflow)
    {
        foreach (char character in text)
        {
            if (!BidiIsolates.IsControl(character)) continue;
            if (character == BidiIsolates.Pop)
            {
                if (overflow > 0) overflow--;
                else if (depth > 0) depth--;
            }
            else if (depth < stack.Length) stack[depth++] = character;
            else overflow++;
        }
    }

    private RenderRowSnapshot MarkBidiIsolates(RenderRowSnapshot row, string? prefix)
    {
        if (!_mayHaveBidiIsolates || row.RowId == 0) return row;
        row.BidiIsolatePrefix = prefix;
        row.HasBidiIsolates = prefix != null || HasIsolates(TextMapAtAbsoluteRow(row.AbsRow));
        return row;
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
            bool hasIsolates = _mayHaveBidiIsolates && (prefix != null || HasIsolates(TextMapAtAbsoluteRow(absRow)));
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
