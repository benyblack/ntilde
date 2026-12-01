namespace Ntilde.VT.Tests;

public sealed class Osc720ScrollbackTests
{
    private static (AnsiParser Parser, TerminalBuffer Buffer) CreateFixture()
    {
        var buffer = new TerminalBuffer(24, 4);
        var parser = new AnsiParser(buffer);
        for (int line = 0; line < 12; line++) parser.Process($"numbered {line}\r\n");
        Assert.True(buffer.Scrollback.Count > 0);
        return (parser, buffer);
    }

    [Fact]
    public void CountedScrollAndSavedLineErase()
        => AssertScrollAndEraseContract();

    internal static void AssertScrollAndEraseContract()
    {
        var (parser, buffer) = CreateFixture();
        int count = buffer.Scrollback.Count;
        long generation = buffer.Scrollback.Generation;
        var screen = ReadScreen(buffer);
        var cursor = (buffer.CursorRow, buffer.CursorCol);
        long tail = buffer.Scrollback.TotalRowsAppended;
        var requested = new List<(int, long, long)>();
        parser.OnScrollbackViewUp = (lines, history, at) => requested.Add((lines, history, at));

        parser.Process("\x1b]720;3\a\x1b]720;99999999999999999\x1b\\");
        Assert.Equal(new[] { (3, generation, tail), (int.MaxValue, generation, tail) }, requested);
        Assert.Equal(count, buffer.Scrollback.Count);
        Assert.Equal(screen, ReadScreen(buffer));
        Assert.Equal(cursor, (buffer.CursorRow, buffer.CursorCol));

        parser.Process("\x1b]720;0\a");
        Assert.Equal(0, buffer.Scrollback.Count);
        Assert.Equal(2, requested.Count);
        Assert.Equal(screen, ReadScreen(buffer));
        Assert.Equal(cursor, (buffer.CursorRow, buffer.CursorCol));
    }

    private static TerminalCell[] ReadScreen(TerminalBuffer buffer)
    {
        buffer.Lock.EnterReadLock();
        try
        {
            return Enumerable.Range(0, buffer.Rows * buffer.Cols)
                .Select(index => buffer.GetCell(index % buffer.Cols, index / buffer.Cols)).ToArray();
        }
        finally
        {
            buffer.Lock.ExitReadLock();
        }
    }

    [Theory]
    [InlineData("\x1b]720\a")]
    [InlineData("\x1b]720;bad\a")]
    [InlineData("\x1b]720;-1\x1b\\")]
    [InlineData("\x1b]720;0;1\a")]
    [InlineData("\x1b]720;00 \a")]
    public void BareAndMalformedRequestsPreserveHistory(string frame)
    {
        var (parser, buffer) = CreateFixture();
        int count = buffer.Scrollback.Count;
        parser.OnScrollbackViewUp = (_, _, _) => Assert.Fail("Unexpected viewport request");
        parser.Process(frame);
        Assert.Equal(count, buffer.Scrollback.Count);
    }

    [Fact]
    public void EmptyCountClearsHistoryAndPositiveCountCannotMoveTheAlternateView()
    {
        var (parser, buffer) = CreateFixture();
        parser.OnScrollbackViewUp = (_, _, _) => Assert.Fail("Unexpected viewport request");
        int count = buffer.Scrollback.Count;
        parser.Process("\x1b[?1049h\x1b]720;2\a\x1b[?1049l");
        Assert.Equal(count, buffer.Scrollback.Count);
        parser.Process("\x1b]720;\x1b\\");
        Assert.Equal(0, buffer.Scrollback.Count);
    }

    [Theory]
    [InlineData("\a")]
    [InlineData("\x1b\\")]
    [InlineData("\u009c")]
    public void TruncatedCountDoesNotEraseSavedLines(string terminator)
    {
        var (parser, buffer) = CreateFixture();
        parser.MaxStringSequenceChars = 8;
        int history = buffer.Scrollback.Count;
        var requests = new List<int>();
        parser.OnScrollbackViewUp = (lines, _, _) => requests.Add(lines);

        parser.Process("\x1b]720;0000");
        parser.Process("1" + terminator);

        Assert.Equal(history, buffer.Scrollback.Count);
        Assert.Empty(requests);
        parser.Process("\x1b]720;2" + terminator);
        Assert.Equal(new[] { 2 }, requests);
        parser.Process("\x1b]720;0000" + terminator);
        Assert.Equal(0, buffer.Scrollback.Count);
    }

    [Theory]
    [InlineData(8, false, false, false)]
    [InlineData(8, false, true, false)]
    [InlineData(16, false, false, false)]
    [InlineData(8, true, false, true)]
    [InlineData(8, false, true, true)]
    public void RestoredCountRequiresCompleteInput(int sourceCap, bool omitMarker, bool splitSt, bool completePrefix)
    {
        var (parser, buffer) = CreateFixture();
        int history = buffer.Scrollback.Count;
        parser.MaxStringSequenceChars = sourceCap;
        parser.Process("\x1b]720;0000" + (completePrefix ? "" : "1") + (splitSt ? "\x1b" : ""));

        var snapshot = buffer.ExportState(0);
        snapshot.Parser = parser.ExportState();
        if (omitMarker) snapshot.Parser.OscTruncated = null;
        var state = TerminalStateSerializer.FromBytes(TerminalStateSerializer.ToBytes(snapshot)).Parser;

        var restored = new AnsiParser(buffer) { MaxStringSequenceChars = 8 };
        restored.ImportState(state);
        restored.Process(splitSt ? "\\" : "\a");

        Assert.Equal(completePrefix && !omitMarker ? 0 : history, buffer.Scrollback.Count);
    }
}
