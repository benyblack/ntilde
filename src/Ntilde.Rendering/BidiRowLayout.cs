using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Ntilde.VT;
using Unicode.Bidi;

namespace Ntilde.Rendering;

/// <summary>Visual column order for a terminal row with explicit or inferred bidi runs.</summary>
public sealed class BidiRowLayout
{
    private readonly Level[] _levels;
    private readonly int[] _visualToLogical;
    private readonly int[] _logicalToVisual;

    private BidiRowLayout(int columns)
    {
        Cells = new RenderCellSnapshot[columns];
        _levels = new Level[columns];
        _visualToLogical = new int[columns];
        _logicalToVisual = new int[columns];
    }

    public RenderCellSnapshot[] Cells { get; }
    public int ToLogical(int visual) => (uint)visual < (uint)_visualToLogical.Length ? _visualToLogical[visual] : visual;
    public int ToVisual(int logical) => (uint)logical < (uint)_logicalToVisual.Length ? _logicalToVisual[logical] : logical;
    public bool IsRightToLeft(int visual) => _levels[visual].IsRtl();

    public bool ContinuesRightToLeftRun(int previous, int next) =>
        _levels[previous] == _levels[next] && ToLogical(previous) == ToLogical(next) + (Cells[next].IsWide ? 2 : 1);

    public IEnumerable<(int Start, int End)> VisualSpans(int logicalStart, int logicalEnd)
    {
        int start = -1;
        for (int visual = 0; visual < _visualToLogical.Length; visual++)
        {
            int logical = _visualToLogical[visual];
            if (logical >= logicalStart && logical < logicalEnd)
            {
                if (start < 0) start = visual;
            }
            else if (start >= 0)
            {
                yield return (start, visual);
                start = -1;
            }
        }
        if (start >= 0) yield return (start, _visualToLogical.Length);
    }

    public static BidiRowLayout? Create(RenderRowSnapshot row, bool inferDirection = false)
    {
        if ((!row.HasBidiIsolates && !inferDirection) || row.Cols <= 0) return null;
        row.Cells = row.BidiLayoutCells ?? row.Cells;
        int bufferCols = row.BufferCols > 0 ? row.BufferCols : row.Cols;
        row.Cols = Math.Min(row.Cells.Length, TerminalBuffer.ColumnsForLineSize(row.LineSize, bufferCols));
        if (row.Cols <= 0) return null;
        List<(int Start, int End)>? inferred = !row.HasBidiIsolates && inferDirection ? FindUnmarkedText(row) : null;
        if (!row.HasBidiIsolates && inferred == null) return null;
        var sourceCells = row.Cells;
        if (inferred != null) row.Cells = ProjectExplicitWidths(row.Cells, inferred);

        return Reorder(row, BuildInput(row, inferred), sourceCells);
    }

    private static LayoutInput BuildInput(in RenderRowSnapshot row, List<(int Start, int End)>? inferred)
    {
        var input = new LayoutInput(row.Cols);
        foreach (char character in row.BidiIsolatePrefix.AsSpan()) input.AppendControl(character);

        int spanIndex = 0;
        for (int column = 0; column < row.Cols; column++)
        {
            AppendInferredBoundaries(input, inferred, ref spanIndex, column);
            var cell = row.Cells[column];
            if (cell.IsWideContinuation && column > 0 && row.Cells[column - 1].IsWide) continue;
            input.AppendCell(column, cell);
        }
        return input;
    }

    private static void AppendInferredBoundaries(LayoutInput input, List<(int Start, int End)>? inferred, ref int index, int column)
    {
        if (inferred == null) return;
        if (index < inferred.Count && inferred[index].End == column)
        {
            input.AppendControl(BidiIsolates.Pop);
            index++;
        }
        if (index < inferred.Count && inferred[index].Start == column) input.AppendControl('\u2068');
    }

    private sealed class LayoutInput(int columns)
    {
        public StringBuilder Text { get; } = new(columns);
        public List<(int Column, int CharacterOffset)> Units { get; } = new(columns);
        private int _depth;

        public void AppendControl(char character)
        {
            Units.Add((-1, Text.Length));
            Text.Append(character);
            _depth = character == BidiIsolates.Pop ? Math.Max(0, _depth - 1) : _depth + 1;
        }

        public void AppendCell(int column, RenderCellSnapshot cell)
        {
            bool hasAnchor = false;
            foreach (char character in cell.Text.AsSpan())
            {
                if (BidiIsolates.IsControl(character))
                {
                    AppendControl(character);
                    continue;
                }

                if (!hasAnchor) Units.Add((column, Text.Length));
                hasAnchor = true;
                AppendVisible(character);
            }
            if (hasAnchor) return;
            Units.Add((column, Text.Length));
            AppendVisible(cell.Character);
        }

        // Outside an isolate, cells keep their existing left-to-right layout.
        private void AppendVisible(char character) => Text.Append(_depth > 0 ? PrintableForBidi(character) : 'A');
    }

    private static BidiRowLayout Reorder(in RenderRowSnapshot row, LayoutInput input, RenderCellSnapshot[] sourceCells)
    {
        var info = BidiInfo.Create(input.Text.ToString(), Level.Ltr());
        var paragraph = info.Paragraphs[0];
        Level[] lineLevels = info.ReorderedLevels(paragraph, paragraph.Range);
        var levels = new Level[input.Units.Count];
        for (int i = 0; i < levels.Length; i++) levels[i] = lineLevels[input.Units[i].CharacterOffset];

        var layout = new BidiRowLayout(row.Cols);
        int visual = 0;
        foreach (int index in BidiInfo.ReorderVisual(levels))
        {
            int logical = input.Units[index].Column;
            if (logical < 0) continue;
            var cell = row.Cells[logical];
            var level = levels[index];
            // Width metadata must not split joined RTL letters. Wide glyphs and LTR
            // text still use the sized painter, including its font fallback.
            if (cell.TextSizing == null && (cell.IsWide || !level.IsRtl()) && sourceCells[logical].TextSizing is { } size)
                cell = cell with { TextSizing = size };
            if (cell.Text is { } marked) cell.Text = BidiIsolates.Remove(marked);
            layout.SetCell(visual++, logical, cell, level);
            if (OwnsWideContinuation(row, logical))
                layout.SetCell(visual++, logical + 1, row.Cells[logical + 1], level);
        }
        return layout;
    }

    private static List<(int Start, int End)>? FindUnmarkedText(in RenderRowSnapshot row)
    {
        List<(int Start, int End)>? spans = null;
        int start = -1;
        int end = 0;
        bool containsRtl = false;
        for (int col = 0; col < row.Cols; col++)
        {
            var cell = AsNaturalWidthCell(row.Cells[col]);
            if (cell.IsWideContinuation) continue;
            bool decoration = IsGridDecoration(cell);

            // Borders, background changes and wide gaps separate TUI columns.
            if (start >= 0 && EndsTextSpan(row.Cells[start], cell, decoration, col - end))
            {
                if (containsRtl) (spans ??= new()).Add((start, end));
                start = -1;
                containsRtl = false;
            }

            if (decoration || IsBlank(cell)) continue;
            if (start < 0) start = col;
            bool wide = cell.IsWide && col + 1 < row.Cols && AsNaturalWidthCell(row.Cells[col + 1]).IsWideContinuation;
            end = col + (wide ? 2 : 1);
            containsRtl |= ContainsRtl(cell);
        }
        if (containsRtl) (spans ??= new()).Add((start, end));
        return spans;
    }

    private static RenderCellSnapshot[] ProjectExplicitWidths(RenderCellSnapshot[] source,
        List<(int Start, int End)> spans)
    {
        RenderCellSnapshot[]? projected = null;
        foreach (var (start, end) in spans)
        {
            for (int col = start; col < end; col++)
            {
                if (source[col].TextSizing == null) continue;
                var cell = AsNaturalWidthCell(source[col]);
                if (cell.TextSizing != null) continue;
                (projected ??= (RenderCellSnapshot[])source.Clone())[col] = cell;
            }
        }
        return projected ?? source;
    }

    // OpenTUI sends single graphemes with OSC 66 width metadata. A grapheme that
    // already fits those cells can join its neighbors without changing grid geometry.
    private static RenderCellSnapshot AsNaturalWidthCell(RenderCellSnapshot cell)
    {
        if (cell.TextSizing is not { } piece) return cell;
        var block = piece.Block;
        if (block.Options is not { Scale: 1, Width: 1 or 2, Fraction: 1, VerticalAlignment: 0, HorizontalAlignment: 0 }
            || UnicodeWidth.GetGraphemeWidth(block.Text) != block.Width
            || StringInfo.GetNextTextElementLength(block.Text.AsSpan()) != block.Text.Length)
            return cell;

        return cell with
        {
            TextSizing = null,
            IsWide = piece.IsAnchor && block.Width == 2,
            IsWideContinuation = !piece.IsAnchor,
        };
    }

    private static bool EndsTextSpan(RenderCellSnapshot start, RenderCellSnapshot cell, bool decoration, int gap) =>
        decoration || gap >= 4 || !SameBackground(start, cell);

    private static bool IsGridDecoration(RenderCellSnapshot cell) =>
        cell.Character is >= '\u2500' and <= '\u259f' || cell.TextSizing != null;

    private static bool IsBlank(RenderCellSnapshot cell) =>
        cell.Text is { } text ? string.IsNullOrWhiteSpace(text) : cell.Character == '\0' || char.IsWhiteSpace(cell.Character);

    private static bool OwnsWideContinuation(in RenderRowSnapshot row, int column) =>
        row.Cells[column].IsWide && column + 1 < row.Cols && row.Cells[column + 1].IsWideContinuation;

    private static bool SameBackground(RenderCellSnapshot left, RenderCellSnapshot right) =>
        left.IsInverse == right.IsInverse && (left.IsInverse
            ? left.Foreground.Equals(right.Foreground) && left.FgIndex == right.FgIndex && left.IsDefaultForeground == right.IsDefaultForeground
            : left.Background.Equals(right.Background) && left.BgIndex == right.BgIndex && left.IsDefaultBackground == right.IsDefaultBackground);

    private static bool ContainsRtl(RenderCellSnapshot cell)
    {
        if (cell.Text is { } text)
        {
            foreach (Rune rune in text.EnumerateRunes())
                if (rune.Value >= 0x0590 && CharData.BidiClass(rune) is BidiClass.R or BidiClass.AL) return true;
            return false;
        }
        return cell.Character >= '\u0590' && CharData.BidiClass(cell.Character) is BidiClass.R or BidiClass.AL;
    }

    private static char PrintableForBidi(char character) =>
        char.IsControl(character) || character is '\u2028' or '\u2029' ? ' ' : character;

    private void SetCell(int visual, int logical, RenderCellSnapshot cell, Level level)
    {
        Cells[visual] = cell;
        _levels[visual] = level;
        _logicalToVisual[logical] = visual;
        _visualToLogical[visual] = logical;
    }
}
