namespace Ntilde.VT.Tests;

public sealed class ColumnModeTests
{
    private const string Seed = "\x1b[2;3r\x1b[?69h\x1b[2;12s\x1b[3;4Hseed";
    private const string Query = "\x1b[?3$p\x1b[?40$p";

    [Fact]
    public void Disabled_and_refused_requests_preserve_the_page()
    {
        var buffer = new TerminalBuffer(80, 5);
        var parser = new AnsiParser(buffer);
        var attempts = new List<int>();
        var replies = new List<string>();
        parser.RequestColumnResize = cols => { attempts.Add(cols); return false; };
        parser.OnResponse = replies.Add;

        parser.Process(Seed + "\x1b[?3h\x1b[?3l" + Query);
        Assert.Empty(attempts);
        Assert.Equal(new[] { "\x1b[?3;2$y", "\x1b[?40;2$y" }, replies);
        replies.Clear();

        parser.Process("\x1b[?40h\x1b[?3h\x1b[?3l" + Query);
        Assert.Equal(new[] { 132, 80 }, attempts);
        Assert.Equal(new[] { "\x1b[?3;2$y", "\x1b[?40;1$y" }, replies);
        Assert.Equal('s', Cell(buffer, 3, 2));
        Assert.Equal((2, 7), (buffer.CursorRow, buffer.CursorCol));
        Assert.Equal((1, 2, 1, 11), (buffer.ScrollTop, buffer.ScrollBottom, buffer.LeftMargin, buffer.RightMargin));
        Assert.Equal(80, buffer.Cols);
    }

    [Fact]
    public void Resize_completes_before_clearing_homing_and_parsing_the_suffix()
    {
        var buffer = new TerminalBuffer(80, 5);
        var parser = new AnsiParser(buffer);
        var calls = new List<int>();
        parser.RequestColumnResize = cols =>
        {
            Assert.False(buffer.Lock.IsWriteLockHeld);
            Assert.Equal('s', Cell(buffer, 3, 2));
            calls.Add(cols);
            buffer.Resize(cols, buffer.Rows);
            return true;
        };

        parser.Process(Seed);
        parser.ProcessBytes("\x1b[?40;3hA"u8);
        Assert.Equal(132, buffer.Cols);
        Assert.True(buffer.Modes.Is132ColumnMode);
        AssertPage(buffer, 'A', 131);

        parser.Process(Seed);
        parser.ProcessBytes("\x1b[?3hB"u8);
        AssertPage(buffer, 'B', 131);

        parser.Process(Seed);
        parser.ProcessBytes("\x1b[?3lC"u8);
        Assert.Equal(80, buffer.Cols);
        Assert.False(buffer.Modes.Is132ColumnMode);
        AssertPage(buffer, 'C', 79);
        Assert.Equal(new[] { 132, 132, 80 }, calls);
    }

    [Fact]
    public void Reset_and_user_resize_keep_mode_and_geometry_honest()
    {
        var buffer = new TerminalBuffer(80, 5);
        var parser = new AnsiParser(buffer);
        parser.RequestColumnResize = cols => { buffer.Resize(cols, buffer.Rows); return true; };

        parser.Process("\x1b[?40;3h\x1b[!p");
        Assert.True(buffer.Modes.AllowsColumnModeSwitch);
        Assert.True(buffer.Modes.Is132ColumnMode);
        parser.Process("\x1b[?40l\x1b[?3l");
        Assert.True(buffer.Modes.Is132ColumnMode);
        Assert.Equal(132, buffer.Cols);

        buffer.Resize(101, 5);
        Assert.False(buffer.Modes.Is132ColumnMode);
        buffer.Resize(132, 6);
        Assert.False(buffer.Modes.Is132ColumnMode);
        parser.Process("\x1b[?40;3h\x1b" + "c");
        Assert.False(buffer.Modes.AllowsColumnModeSwitch);
        Assert.False(buffer.Modes.Is132ColumnMode);
        Assert.Equal(132, buffer.Cols);
    }

    [Fact]
    public void Parser_without_a_host_leaves_both_modes_unrecognized()
    {
        var buffer = new TerminalBuffer(80, 5);
        var parser = new AnsiParser(buffer);
        var replies = new List<string>();
        parser.OnResponse = replies.Add;
        parser.Process(Seed + "\x1b[?40;3h" + Query);
        Assert.Equal(new[] { "\x1b[?3;0$y", "\x1b[?40;0$y" }, replies);
        Assert.Equal('s', Cell(buffer, 3, 2));
    }

    [Fact]
    public void State_transfer_preserves_the_gate_and_successful_wide_mode()
    {
        var buffer = new TerminalBuffer(80, 5);
        var parser = new AnsiParser(buffer);
        parser.RequestColumnResize = cols => { buffer.Resize(cols, buffer.Rows); return true; };
        parser.Process("\x1b[?40;3h");

        var restored = new TerminalBuffer(132, 5);
        restored.ImportState(TerminalStateSerializer.FromBytes(TerminalStateSerializer.ToBytes(buffer.ExportState(int.MaxValue))));
        Assert.True(restored.Modes.AllowsColumnModeSwitch);
        Assert.True(restored.Modes.Is132ColumnMode);
        var replacement = new AnsiParser(restored);
        replacement.ResetColumnMode();
        Assert.False(restored.Modes.AllowsColumnModeSwitch);
        Assert.False(restored.Modes.Is132ColumnMode);
        Assert.Equal(132, restored.Cols);
    }

    private static char Cell(TerminalBuffer buffer, int col, int row)
    {
        buffer.Lock.EnterReadLock();
        try { return buffer.GetCell(col, row).Character; }
        finally { buffer.Lock.ExitReadLock(); }
    }

    private static void AssertPage(TerminalBuffer buffer, char first, int right)
    {
        Assert.Equal(first, Cell(buffer, 0, 0));
        Assert.Equal(' ', Cell(buffer, 3, 2));
        Assert.Equal((0, 1), (buffer.CursorRow, buffer.CursorCol));
        Assert.Equal((0, 4, 0, right), (buffer.ScrollTop, buffer.ScrollBottom, buffer.LeftMargin, buffer.RightMargin));
        Assert.False(buffer.Modes.IsLeftRightMarginMode);
    }
}
