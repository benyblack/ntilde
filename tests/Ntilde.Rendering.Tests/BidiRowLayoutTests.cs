using System.Linq;
using Ntilde.VT;

namespace Ntilde.Rendering.Tests;

public class BidiRowLayoutTests
{
    [Fact]
    public void PersianSentenceReversesByRunAndItsFilenameReadsLeftToRight()
    {
        const string file = "TransactionsList.md";
        var buffer = new TerminalBuffer(80, 2);
        new AnsiParser(buffer).Process($"- \u2067سلام \u2066{file}\u2069 دنیا\u2069 END");
        Assert.True(buffer.TryGetBidiRowSnapshot(0, 80, out var row));
        var layout = Assert.IsType<BidiRowLayout>(BidiRowLayout.Create(row));

        Assert.StartsWith($"- ایند {file} مالس END", VisualText(layout));
        Assert.True(layout.IsRightToLeft(2));
        Assert.False(layout.IsRightToLeft(7));
        Assert.Equal(2, layout.ToLogical(layout.ToVisual(2)));
        Assert.Equal(10 + file.Length, layout.ToVisual(3));
    }

    [Fact]
    public void AdjacentIsolatesStayInTheirOwnSlotsAndWideCellsKeepTheirContinuation()
    {
        var buffer = new TerminalBuffer(24, 2);
        new AnsiParser(buffer).Process("\u2067اب\u2069\u2067جد\u2069 \u2067ا🙂ب\u2069");
        Assert.True(buffer.TryGetBidiRowSnapshot(0, 24, out var row));
        var layout = Assert.IsType<BidiRowLayout>(BidiRowLayout.Create(row));

        Assert.StartsWith("بادج ب🙂ا", VisualText(layout));
        Assert.True(layout.Cells[6].IsWide);
        Assert.True(layout.Cells[7].IsWideContinuation);
        Assert.Equal(layout.ToLogical(6) + 1, layout.ToLogical(7));
    }

    [Fact]
    public void WrappedRowAndSelectionUseTheSameLogicalColumnMap()
    {
        var buffer = new TerminalBuffer(5, 3);
        new AnsiParser(buffer).Process("\u2067سلام دنیاست\u2069");
        Assert.True(buffer.TryGetBidiRowSnapshot(1, 5, out var row));
        var layout = Assert.IsType<BidiRowLayout>(BidiRowLayout.Create(row));
        Assert.Equal("سایند", VisualText(layout));
        Assert.Equal(0, layout.ToLogical(4));
        Assert.Equal(new[] { (3, 5) }, layout.VisualSpans(0, 2).ToArray());
    }

    [Fact]
    public void AutomaticLayoutInfersAnUnmarkedOpenCodeLineWithoutMovingAdjacentColumns()
    {
        var buffer = new TerminalBuffer(60, 2);
        new AnsiParser(buffer).Process("\x1b[?1049h\x1b[48;2;10;10;10m┃ سلام Index دنیا    │ Status");
        Assert.True(buffer.TryGetBidiRowSnapshot(0, 60, out var row, includeUnmarked: true));
        Assert.Null(BidiRowLayout.Create(row));
        var layout = Assert.IsType<BidiRowLayout>(BidiRowLayout.Create(row, inferDirection: true));
        Assert.StartsWith("┃ ایند Index مالس    │ Status", VisualText(layout));
        Assert.Equal(0, layout.ToVisual(0));
        Assert.Equal(16, layout.ToVisual(2));
    }

    [Fact]
    public void OpenCodeExplicitGraphemeWidthsTakePartInTheSameBidiRun()
    {
        var buffer = new TerminalBuffer(30, 2);
        new AnsiParser(buffer).Process("\x1b[?1049h┃  \x1b]66;w=1;س\x1b\\\x1b]66;w=1;ل\x1b\\"
            + "\x1b]66;w=1;ا\x1b\\\x1b]66;w=1;م\x1b\\\x1b]66;w=2;🙂\x1b\\"
            + "\x1b]66;w=1;ب\x1b\\\x1b]66;w=2;今\x1b\\\x1b]66;s=2:w=1;X\x1b\\");

        Assert.True(buffer.TryGetBidiRowSnapshot(0, 30, out var row, includeUnmarked: true));
        Assert.Null(BidiRowLayout.Create(row));
        var layout = Assert.IsType<BidiRowLayout>(BidiRowLayout.Create(row, inferDirection: true));

        Assert.StartsWith("┃  今ب🙂مالسX", VisualText(layout));
        Assert.True(layout.Cells[3].IsWide);
        Assert.True(layout.Cells[4].IsWideContinuation);
        Assert.Equal(5, layout.ToVisual(9));
        Assert.Equal(9, layout.ToLogical(5));
        Assert.NotNull(row.Cells[3].TextSizing);
        Assert.Null(layout.Cells[11].TextSizing);
        Assert.Same(row.Cells[10].TextSizing, layout.Cells[3].TextSizing);
        Assert.Same(row.Cells[7].TextSizing, layout.Cells[6].TextSizing);
        Assert.Same(row.Cells[12].TextSizing, layout.Cells[12].TextSizing);
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 4)]
    public void AClippedViewUsesTheSameBidiOrderingAsTheLogicalGrid(bool doubleWidth, int logicalTextWidth)
    {
        var buffer = new TerminalBuffer(12, 2);
        var parser = new AnsiParser(buffer);
        parser.Process("\x1b[?1049h");
        if (doubleWidth) parser.Process("\x1b#6");
        parser.Process("\u2067ابجده\u2069");
        buffer.Resize(8, 2);

        using var frame = buffer.CaptureRenderSnapshot(
            new RenderSnapshotRequest { ViewportCols = 3, ViewportRows = 2, Isolated = true }, out _);
        var drawn = Assert.IsType<BidiRowLayout>(BidiRowLayout.Create(frame.RowsData.Array[0]));
        Assert.True(buffer.TryGetBidiRowSnapshot(0, doubleWidth ? 4 : 8, out var fullRow));
        var input = Assert.IsType<BidiRowLayout>(BidiRowLayout.Create(fullRow));

        Assert.Equal(logicalTextWidth - 1, drawn.ToLogical(0));
        Assert.Equal(input.ToLogical(0), drawn.ToLogical(0));
        Assert.Equal(input.ToLogical(2), drawn.ToLogical(2));
    }

    private static string VisualText(BidiRowLayout layout) =>
        string.Concat(layout.Cells.Where(cell => !cell.IsWideContinuation).Select(cell => cell.Text ?? cell.Character.ToString()));
}
