using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Ntilde.VT;
using Xunit;

namespace Ntilde.VT.Tests;

/// <summary>
/// Which rows a click reaches the shell's prompt on (OSC 133 <c>click_events</c>) must not depend on where the output
/// was cut into writes. Where it is cut is an accident of how it was read from the pty: the same bytes arrive in one
/// read or in several, and the parser flushes its text at the end of each.
/// </summary>
public class PromptClickChunkingTests
{
    // A clickable prompt on the first row, then a scrolling region of rows 2 and 3 with the cursor at its top.
    private const string PromptAboveATwoRowRegion = "\x1b]133;A;click_events=1\x07\x1b[2;3r\x1b[2;1H";

    [Fact]
    public void TextThatScrollsTheRegionItWasWrittenInto_DropsThePrompt_InOnePieceAsInTwo()
    {
        // Four columns: "12345678" fills both rows of the region and "9" wraps at its bottom, which scrolls it. By
        // then the prompt's text reaches into the region, so the scroll drops the prompt: the rows it covered hold
        // other text now.
        string[] twoPieces = { PromptAboveATwoRowRegion, "12345678", "9" };
        string[] onePiece = { PromptAboveATwoRowRegion, "123456789" };

        Assert.Equal(new int?[] { null, null, null, null }, ClickRows(Feed(4, 4, twoPieces)));
        Assert.Equal(new int?[] { null, null, null, null }, ClickRows(Feed(4, 4, onePiece)));
    }

    [Fact]
    public void TextThatDoesNotScroll_KeepsThePrompt_HoweverItIsCut()
    {
        // Seven characters end on the region's second row without wrapping: nothing scrolls, and the prompt runs from
        // its own row through the text.
        int?[] expected = { 1, 2, 3, null };
        Assert.Equal(expected, ClickRows(Feed(4, 4, PromptAboveATwoRowRegion, "1234567")));
        Assert.Equal(expected, ClickRows(Feed(4, 4, PromptAboveATwoRowRegion, "1234", "567")));
        Assert.Equal(expected, ClickRows(Feed(4, 4, PromptAboveATwoRowRegion, "1", "2", "3", "4", "5", "6", "7")));
    }

    [Theory]
    [InlineData("123456789")]
    [InlineData("1234567890abcdefg")]
    [InlineData("12345678é9")]
    [InlineData("中文中文中文x")]
    [InlineData("1234\r\n5678\r\n9")]
    public void EveryCutOfTheSameText_LeavesTheSameClickableRows(string text)
    {
        byte[] setup = Encoding.UTF8.GetBytes(PromptAboveATwoRowRegion);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int?[] whole = ClickRows(Feed(4, 4, setup, bytes));

        for (int cut = 1; cut < bytes.Length; cut++)
        {
            int?[] cutInTwo = ClickRows(Feed(4, 4, setup, bytes[..cut], bytes[cut..]));
            Assert.True(whole.SequenceEqual(cutInTwo), $"cut at byte {cut}: {Describe(cutInTwo)}, whole: {Describe(whole)}");
        }

        int?[] byteByByte = ClickRows(Feed(4, 4, new[] { setup }.Concat(bytes.Select(b => new[] { b })).ToArray()));
        Assert.True(whole.SequenceEqual(byteByByte), $"byte by byte: {Describe(byteByByte)}, whole: {Describe(whole)}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void RandomOutput_LeavesTheSameClickableRows_HoweverItIsCut(int seed)
    {
        (int Cols, int Rows)[] grids = { (20, 6), (5, 3), (80, 24), (4, 4), (2, 2) };
        int[] chunks = { 1, 3, 7, 64 };
        var rng = new Random(seed);
        for (int iteration = 0; iteration < 200; iteration++)
        {
            byte[] bytes = BulkAsciiWriteTests.RandomStream(rng, tokens: 80);
            (int cols, int rows) = grids[rng.Next(grids.Length)];
            int?[] whole = ClickRows(Feed(cols, rows, bytes));
            foreach (int chunk in chunks)
            {
                int?[] chunked = ClickRows(Feed(cols, rows, Cut(bytes, chunk)));
                Assert.True(whole.SequenceEqual(chunked),
                    $"seed {seed} iteration {iteration} ({cols}x{rows}) in chunks of {chunk}: {Describe(chunked)}, whole: {Describe(whole)}");
            }
        }
    }

    private static byte[][] Cut(byte[] bytes, int chunk)
    {
        var pieces = new List<byte[]>();
        for (int at = 0; at < bytes.Length; at += chunk) pieces.Add(bytes[at..Math.Min(bytes.Length, at + chunk)]);
        return pieces.ToArray();
    }

    private static TerminalBuffer Feed(int cols, int rows, params string[] pieces) =>
        Feed(cols, rows, pieces.Select(Encoding.UTF8.GetBytes).ToArray());

    private static TerminalBuffer Feed(int cols, int rows, params byte[][] pieces)
    {
        var buffer = new TerminalBuffer(cols, rows) { MaxHistory = 50 };
        var parser = new AnsiParser(buffer);
        foreach (byte[] piece in pieces) parser.ProcessBytes(piece);
        return buffer;
    }

    /// <summary>For each row of the screen, the row a click there is reported as, or null where it is not.</summary>
    private static int?[] ClickRows(TerminalBuffer buffer)
    {
        var rows = new int?[buffer.Rows];
        for (int row = 0; row < rows.Length; row++)
        {
            if (buffer.TryGetPromptClickRow(row, out int wireRow, out _)) rows[row] = wireRow;
        }

        return rows;
    }

    private static string Describe(int?[] rows) =>
        "[" + string.Join(",", rows.Select(row => row?.ToString(CultureInfo.InvariantCulture) ?? "-")) + "]";
}
