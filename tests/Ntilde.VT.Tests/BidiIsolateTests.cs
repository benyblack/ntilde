using System.Linq;

namespace Ntilde.VT.Tests;

public class BidiIsolateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenCodeIsolatesDoNotOccupyColumnsAndCopyStaysLogical(bool alternateScreen)
    {
        const string plain = "لطفاً فایل `TransactionsList.md` را بررسی کنید.";
        const string marked = "\u2067لطفاً فایل `\u2066TransactionsList.md\u2069` را بررسی کنید.\u2069";
        var buffer = new TerminalBuffer(100, 4);
        var parser = new AnsiParser(buffer);
        if (alternateScreen) parser.Process("\x1b[?1049h");
        foreach (char character in marked) parser.Process(character.ToString());
        Assert.Equal(46, buffer.InternalCursorCol);

        var selection = new SelectionState { IsActive = true, Start = (0, 0), End = (0, 45) };
        buffer.Lock.EnterReadLock();
        try
        {
            string copy = selection.GetSelectedText(buffer);
            Assert.Equal(marked, copy);
            Assert.Equal(plain, BidiIsolates.Remove(copy));
        }
        finally { buffer.Lock.ExitReadLock(); }
    }

    [Fact]
    public void PdiAtRightMarginDoesNotAdvancePendingWrap()
    {
        var buffer = new TerminalBuffer(4, 3);
        var parser = new AnsiParser(buffer);
        parser.Process("\u2067سلام");
        parser.Process("\u2069");

        Assert.Equal(0, buffer.InternalCursorRow);
        Assert.Equal(3, buffer.InternalCursorCol);
        Assert.True(buffer.TryGetBidiRowSnapshot(0, 4, out var marked));
        Assert.Equal("م\u2069", marked.Cells[3].Text);
        parser.Process("X");
        Assert.Equal(1, buffer.InternalCursorRow);
        Assert.Equal(1, buffer.InternalCursorCol);
    }

    [Fact]
    public void SoftWrapCarriesAnOpenIsolateEvenWhenTheHeadHasScrolledOutOfView()
    {
        var buffer = new TerminalBuffer(4, 2);
        var parser = new AnsiParser(buffer);
        parser.Process("\u2067سلامدنیا\u2069!\r\nX");
        Assert.True(buffer.TryGetBidiRowSnapshot(1, 4, out var continuation));
        Assert.Equal("\u2067", continuation.BidiIsolatePrefix);
        Assert.False(buffer.TryGetBidiRowSnapshot(2, 4, out _));
        Assert.False(buffer.TryGetBidiRowSnapshot(3, 4, out _));
    }

    [Fact]
    public void ClearingAnAlternateScreenRowRemovesItsIsolates()
    {
        var buffer = new TerminalBuffer(20, 2);
        var parser = new AnsiParser(buffer);
        parser.Process("\x1b[?1049h\u2067سلام\u2069");
        Assert.True(buffer.TryGetBidiRowSnapshot(0, 20, out _));
        parser.Process("\r\x1b[2Kplain");
        Assert.False(buffer.TryGetBidiRowSnapshot(0, 20, out _));
    }

    [Fact]
    public void IsolateInitiatorSurvivesAStreamCheckpointBeforeTheFirstGlyph()
    {
        var buffer = new TerminalBuffer(20, 2);
        new AnsiParser(buffer).Process("\u2067");
        var restored = new TerminalBuffer(20, 2);
        restored.ImportState(buffer.ExportState(0));
        new AnsiParser(restored).Process("سلام\u2069");

        Assert.Equal(4, restored.InternalCursorCol);
        Assert.True(restored.TryGetBidiRowSnapshot(0, 20, out var row));
        Assert.Equal("\u2067س", row.Cells[0].Text);
        Assert.Equal("م\u2069", row.Cells[3].Text);
    }

    [Fact]
    public void EmptyHistoryCheckpointPreservesTheInheritedIsolateOfItsFirstRow()
    {
        var buffer = new TerminalBuffer(4, 2);
        new AnsiParser(buffer).Process("\u2067سلامدنیاا");
        var restored = new TerminalBuffer(4, 2);
        restored.ImportState(buffer.ExportState(0));

        Assert.True(restored.TryGetBidiRowSnapshot(0, 4, out var first));
        Assert.Equal("\u2067", first.BidiIsolatePrefix);
    }

    [Fact]
    public void MovingAwayAndBackDiscardsAnInitiatorAtTheOldCursor()
    {
        var buffer = new TerminalBuffer(12, 3);
        new AnsiParser(buffer).Process("\u2067\x1b" + "D\x1bMسلام");
        Assert.False(buffer.TryGetBidiRowSnapshot(0, 12, out _));
    }

    [Fact]
    public void UnattachedCombiningMarkDoesNotConsumeAnInitiator()
    {
        var buffer = new TerminalBuffer(12, 2);
        var parser = new AnsiParser(buffer);
        parser.Process("\u2067");
        parser.Process("\u0301");
        parser.Process("سلام\u2069");

        Assert.True(buffer.TryGetBidiRowSnapshot(0, 12, out var row));
        Assert.Equal("\u2067س", row.Cells[0].Text);
        Assert.Equal(4, buffer.InternalCursorCol);
    }

    [Fact]
    public void SplitFlagAttachesAcrossChunksInsideAnIsolate()
    {
        var buffer = new TerminalBuffer(12, 2);
        var parser = new AnsiParser(buffer);
        parser.Process("\u2067\U0001F1FA");
        parser.Process("\U0001F1F8\u2069");

        Assert.True(buffer.TryGetBidiRowSnapshot(0, 12, out var row));
        Assert.Equal("\u2067🇺🇸\u2069", row.Cells[0].Text);
        Assert.Equal(2, buffer.InternalCursorCol);
    }

    [Fact]
    public void RemovingAnInheritedIsolateInvalidatesAnUnchangedContinuation()
    {
        var buffer = new TerminalBuffer(4, 3);
        var parser = new AnsiParser(buffer);
        parser.Process("\u2067سلامدنیا!\u2069");
        var request = new RenderSnapshotRequest { ViewportRows = 3, ViewportCols = 4 };
        using var before = buffer.CaptureRenderSnapshot(request, out _);
        parser.Process("\x1b[1;1HX");
        using var after = buffer.CaptureRenderSnapshot(request, out _);

        Assert.Equal("\u2067", before.RowsData.Array[1].BidiIsolatePrefix);
        Assert.Null(after.RowsData.Array[1].BidiIsolatePrefix);
        Assert.Equal(before.RowsData.Array[1].Revision, after.RowsData.Array[1].Revision);
        Assert.Contains(after.DirtySpans.Array.Take(after.DirtySpans.Length),
            span => span.Row == 1 && span.ColStart == 0 && span.ColEnd >= 3);
    }

    [Fact]
    public void AttachedCombiningMarkKeepsAnInitiatorForTheNextCell()
    {
        var buffer = new TerminalBuffer(12, 2);
        var parser = new AnsiParser(buffer);
        parser.Process("A\u2067");
        parser.Process("\u0301");
        parser.Process("سلام\u2069");

        Assert.True(buffer.TryGetBidiRowSnapshot(0, 12, out var row));
        Assert.Equal("A\u0301", row.Cells[0].Text);
        Assert.Equal("\u2067س", row.Cells[1].Text);
    }

    [Fact]
    public void LineSizeBoundaryStopsAnIsolateAtAHistoryCutOrEviction()
    {
        var buffer = new TerminalBuffer(4, 2);
        new AnsiParser(buffer).Process("\u2067abcdX");
        buffer.SetLineSize(LineSize.DoubleWidth);
        buffer.ScrollUp();
        Assert.Null(buffer.ExportState(0).ScrollbackBidiPrefix);

        buffer.MaxScrollbackBytesLimit = 1;
        Assert.False(buffer.TryGetBidiRowSnapshot(0, 4, out _));
    }

    [Fact]
    public void ClippedBidiRowRetainsLogicalSelectionAndSearchRanges()
    {
        var buffer = new TerminalBuffer(12, 2);
        new AnsiParser(buffer).Process("\u2067ابجده\u2069");
        var selection = new SelectionState { IsActive = true, Start = (0, 3), End = (0, 4) };
        var request = new RenderSnapshotRequest
        {
            ViewportRows = 2,
            ViewportCols = 3,
            Selection = selection,
            SearchMatches = buffer.FindMatches("ه", useRegex: false, caseSensitive: true),
            ActiveSearchIndex = 0,
        };
        using var snapshot = buffer.CaptureRenderSnapshot(request, out _);
        var selected = snapshot.SelectionRows.Array[0];
        Assert.Equal((3, 4), (selected.ColStart, selected.ColEnd));
        Assert.Equal(1, snapshot.SearchHighlights.Length);
        Assert.Equal(4, snapshot.SearchHighlights.Array[0].StartCol);
    }
}
