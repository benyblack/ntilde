using System;
using System.Collections.Generic;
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

    public static BidiRowLayout? Create(in RenderRowSnapshot row, bool inferDirection = false)
    {
        if (row.Cols <= 0 || row.Cells.Length < row.Cols) return null;
        List<(int Start, int End)>? inferred = !row.HasBidiIsolates && inferDirection ? FindUnmarkedText(row) : null;
        if (!row.HasBidiIsolates && inferred == null) return null;

        var text = new StringBuilder(row.Cols);
        var units = new List<(int Column, int CharacterOffset)>(row.Cols);
        string prefix = row.BidiIsolatePrefix ?? "";
        int depth = 0;
        void AppendControl(char character)
        {
            units.Add((-1, text.Length));
            text.Append(character);
            depth = character == BidiIsolates.Pop ? Math.Max(0, depth - 1) : depth + 1;
        }

        foreach (char character in prefix) AppendControl(character);
        int spanIndex = 0;
        for (int column = 0; column < row.Cols; column++)
        {
            if (inferred != null)
            {
                if (spanIndex < inferred.Count && inferred[spanIndex].End == column)
                {
                    AppendControl(BidiIsolates.Pop);
                    spanIndex++;
                }
                if (spanIndex < inferred.Count && inferred[spanIndex].Start == column) AppendControl('\u2068');
            }

            var cell = row.Cells[column];
            if (cell.IsWideContinuation && column > 0 && row.Cells[column - 1].IsWide) continue;

            int characterOffset = -1;
            if (cell.Text is { Length: > 0 } cluster)
            {
                foreach (char character in cluster)
                {
                    if (BidiIsolates.IsControl(character))
                    {
                        AppendControl(character);
                    }
                    else
                    {
                        if (characterOffset < 0)
                        {
                            characterOffset = text.Length;
                            units.Add((column, characterOffset));
                        }
                        // Outside the marked span, cells have the terminal's ordinary fixed LTR layout.
                        text.Append(depth > 0 ? PrintableForBidi(character) : 'A');
                    }
                }
            }
            if (characterOffset < 0)
            {
                units.Add((column, text.Length));
                text.Append(depth > 0 ? PrintableForBidi(cell.Character) : 'A');
            }
        }

        var info = BidiInfo.Create(text.ToString(), Level.Ltr());
        var paragraph = info.Paragraphs[0];
        Level[] lineLevels = info.ReorderedLevels(paragraph, paragraph.Range);
        var levels = new Level[units.Count];
        for (int i = 0; i < units.Count; i++) levels[i] = lineLevels[units[i].CharacterOffset];

        var layout = new BidiRowLayout(row.Cols);
        int visual = 0;
        foreach (int index in BidiInfo.ReorderVisual(levels))
        {
            int logical = units[index].Column;
            if (logical < 0) continue;
            var cell = row.Cells[logical];
            if (cell.Text is { } marked) cell.Text = BidiIsolates.Remove(marked);
            layout.SetCell(visual++, logical, cell, levels[index]);
            if (cell.IsWide && logical + 1 < row.Cols && row.Cells[logical + 1].IsWideContinuation)
                layout.SetCell(visual++, logical + 1, row.Cells[logical + 1], levels[index]);
        }
        return layout;
    }

    private static List<(int Start, int End)>? FindUnmarkedText(in RenderRowSnapshot row)
    {
        List<(int Start, int End)>? spans = null;
        int start = -1;
        int end = 0;
        bool containsRtl = false;
        for (int col = 0; col <= row.Cols; col++)
        {
            var cell = col < row.Cols ? row.Cells[col] : default;
            if (cell.IsWideContinuation) continue;
            bool decoration = cell.Character is >= '\u2500' and <= '\u259f' || cell.TextSizing != null;

            // TUI columns commonly use borders, their own background, or a gap of blank cells.
            // Keep each text span in its original slot when inferring its direction.
            if (start >= 0 && (col == row.Cols || decoration
                || col - end >= 4 || !SameBackground(row.Cells[start], cell)))
            {
                if (containsRtl) (spans ??= new()).Add((start, end));
                start = -1;
                containsRtl = false;
            }

            if (col == row.Cols || decoration ||
                (cell.Text is { } text ? string.IsNullOrWhiteSpace(text) : cell.Character == '\0' || char.IsWhiteSpace(cell.Character)))
                continue;

            if (start < 0) start = col;
            end = col + (cell.IsWide && col + 1 < row.Cols && row.Cells[col + 1].IsWideContinuation ? 2 : 1);
            containsRtl |= ContainsRtl(cell);
        }
        return spans;
    }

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
