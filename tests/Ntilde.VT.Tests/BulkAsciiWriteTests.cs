using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Ntilde.VT;
using Ntilde.VT.Tests.StateTransfer;
using Xunit;

namespace Ntilde.VT.Tests;

/// <summary>
/// The bulk store for runs of printable ASCII (<c>TerminalBuffer.TryWriteAsciiRun</c>, fed by
/// <c>AnsiParser.TryWriteAsciiRun</c>) is an optimisation of the per-character write path and nothing else: for any
/// output it must leave the buffer and the parser exactly as that path does. Every test here runs the same bytes
/// through both and compares the whole exported state, plus the row bookkeeping the export does not carry.
/// </summary>
public class BulkAsciiWriteTests
{
    private static readonly int[] ChunkSizes = { 1, 7, 64, 4096 };

    public static TheoryData<string> CorpusStreams()
    {
        var data = new TheoryData<string>();
        foreach ((string name, _) in ParityCorpus.All()) data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(CorpusStreams))]
    public void RecordedAndSyntheticStreams_LeaveTheSameState(string name)
    {
        byte[] bytes = ParityCorpus.All().First(stream => stream.Name == name).Bytes;
        AssertSameAsPerCharacterPath(name, bytes, cols: 80, rows: 24, chunk: 4096);
        AssertSameAsPerCharacterPath(name, bytes, cols: 80, rows: 24, chunk: 7);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void RandomOutput_LeavesTheSameState(int seed)
    {
        (int Cols, int Rows)[] grids = { (20, 6), (80, 24), (5, 3), (120, 40), (2, 2) };
        var rng = new Random(seed);
        for (int iteration = 0; iteration < 150; iteration++)
        {
            byte[] bytes = RandomStream(rng, tokens: 120);
            (int cols, int rows) = grids[rng.Next(grids.Length)];
            int chunk = ChunkSizes[rng.Next(ChunkSizes.Length)];
            AssertSameAsPerCharacterPath($"seed {seed} iteration {iteration} ({cols}x{rows}, chunk {chunk})", bytes, cols, rows, chunk);
        }
    }

    [Fact]
    public void RunThatFillsTheRow_LeavesTheCursorWaitingToWrap()
    {
        var buffer = new TerminalBuffer(cols: 10, rows: 3);
        var parser = new AnsiParser(buffer);

        parser.ProcessBytes("0123456789"u8);

        Assert.Equal(9, buffer.CursorCol);
        Assert.Equal(0, buffer.CursorRow);
        Assert.True(buffer.IsPendingWrap);

        parser.ProcessBytes("ab"u8);

        Assert.Equal(2, buffer.CursorCol);
        Assert.Equal(1, buffer.CursorRow);
        Assert.Equal("0123456789", RowText(buffer, 0));
        Assert.Equal("ab        ", RowText(buffer, 1));
        Assert.True(buffer.ViewportRows[0].IsWrapped);
    }

    [Fact]
    public void CharacterBeforeACombiningMark_IsLeftToSegmentation()
    {
        // "e" + U+0301 is one cluster. The "e" must not be stored alone and the mark attached afterwards, by a
        // different route than the one a single flush takes: text that runs on into a character outside ASCII is
        // left to the flush whole.
        byte[] bytes = Encoding.UTF8.GetBytes("abcéfg");
        AssertSameAsPerCharacterPath("combining mark", bytes, cols: 20, rows: 3, chunk: 4096);

        var buffer = new TerminalBuffer(cols: 20, rows: 3);
        new AnsiParser(buffer).ProcessBytes(bytes);
        Assert.Equal("é", buffer.ViewportRows[0].GetExtendedText(3));
        Assert.Equal('f', buffer.ViewportRows[0].Cells[4].Character);
    }

    [Theory]
    [InlineData("12345678é")]
    [InlineData("12345678")]
    [InlineData("1234567\r\n8é")]
    public void ClickablePromptAboveAScrollingRegion_IsClickableOnTheSameRowsOnBothPaths(string text)
    {
        // The prompt's clickable rows follow the text written after it, and a scroll of the region that text is in
        // drops the prompt. Both paths must agree on which rows are left clickable (PromptClickChunkingTests has what
        // those rows are, and that they do not depend on how the text was cut into writes).
        byte[] bytes = Encoding.UTF8.GetBytes("\x1b]133;A;click_events=1\x07\x1b[2;3r\x1b[2;1H" + text);
        AssertSameAsPerCharacterPath("clickable prompt", bytes, cols: 4, rows: 4, chunk: 4096);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(5000)]
    [InlineData(16 * 1024)]
    [InlineData(16 * 1024 + 1)]
    [InlineData(40_000)]
    public void LongRun_IsOneWriteWhateverItsLength(int length)
    {
        // Past the parser's first buffer, and past the longest run it takes at all: the same state either way, with
        // a clickable prompt above a scrolling region to show a run that reached the buffer in pieces.
        var text = new StringBuilder("\x1b]133;A;click_events=1\x07\x1b[2;3r\x1b[2;1H");
        for (int i = 0; i < length; i++) text.Append((char)('!' + i % 90));
        // Nothing after the run: a line feed would scroll the region once more and drop the prompt on both paths.
        byte[] bytes = Encoding.ASCII.GetBytes(text.ToString());
        AssertSameAsPerCharacterPath($"run of {length}", bytes, cols: 7, rows: 4, chunk: bytes.Length);
        AssertSameAsPerCharacterPath($"run of {length}, wide", bytes, cols: 120, rows: 40, chunk: bytes.Length);
    }

    [Fact]
    public void Rep_RepeatsTheLastCharacterOfARun()
    {
        byte[] bytes = Encoding.ASCII.GetBytes("xyz\x1b[3b!");
        AssertSameAsPerCharacterPath("rep", bytes, cols: 20, rows: 3, chunk: 4096);

        var buffer = new TerminalBuffer(cols: 20, rows: 3);
        new AnsiParser(buffer).ProcessBytes(bytes);
        Assert.Equal("xyzzzz!", RowText(buffer, 0).TrimEnd());
    }

    [Theory]
    [InlineData("\x1b[4h")]                    // insert mode
    [InlineData("\x1b[?7l")]                   // autowrap off
    [InlineData("\x1b[?69h\x1b[3;8s")]         // left and right margins
    [InlineData("\x1b#6")]                     // double-width line
    [InlineData("\x1b[1\"q")]                  // protected characters
    [InlineData("\x1b]8;;http://example.test\x1b\\")] // an open hyperlink
    [InlineData("\x1b[4:3m")]                  // a curly underline
    [InlineData("\x1b[58;5;196m\x1b[4m")]      // a coloured underline
    [InlineData("\x1b[53m")]                   // overline
    [InlineData("\x1b(0")]                     // DEC special graphics in GL
    [InlineData("\x0e\x1b)0")]                 // G1 shifted in, then designated
    [InlineData("\x1bN")]                      // single shift
    [InlineData("\x1b[?2l")]                   // VT52
    [InlineData("\x1b]66;s=2;big\x07")]        // sized text on the row
    [InlineData("\x1b]133;A\x07$ \x1b]133;B\x07")] // prompt marks
    [InlineData("中文😊é")]              // a row that already holds extended text
    public void StateTheRunMustNotBypass_LeavesTheSameState(string prefix)
    {
        string text = prefix + "The quick brown fox jumps over the lazy dog. 0123456789\r\nsecond line ~!@#\x1b[2;3Hover";
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        foreach (int chunk in ChunkSizes)
        {
            AssertSameAsPerCharacterPath($"{prefix.Replace('\x1b', '^')} chunk {chunk}", bytes, cols: 12, rows: 5, chunk);
        }
    }

    private static void AssertSameAsPerCharacterPath(string where, byte[] bytes, int cols, int rows, int chunk)
    {
        (TerminalBuffer expectedBuffer, AnsiParser expectedParser) = Run(bytes, cols, rows, chunk, bulk: false);
        (TerminalBuffer actualBuffer, AnsiParser actualParser) = Run(bytes, cols, rows, chunk, bulk: true);

        // Synchronized output ends by itself 200 ms after it began, on the wall clock, so a run that was held up while
        // it was on would differ from the other in that flag alone. It is no part of what is written where: both end
        // it before they are compared.
        expectedBuffer.EndSync();
        actualBuffer.EndSync();

        TerminalStateAssert.AssertEquivalent(where, expectedBuffer, expectedParser, actualBuffer, actualParser);

        // That assertion names what diverged, for the parts of the state it knows. The export carries more that a
        // write decides: which cells are protected, and the style and colour of each cell's underline. So the whole
        // of it is compared as well, as it is serialized.
        Assert.True(Exported(expectedBuffer) == Exported(actualBuffer), $"{where}: the exported state differs in a part the named comparisons do not cover");

        // Not part of the exported state, but read by rendering (the revision keys the row-picture cache) and by
        // reflow (the written and wrapped extents).
        for (int row = 0; row < rows; row++)
        {
            TerminalRow expected = expectedBuffer.ViewportRows[row];
            TerminalRow actual = actualBuffer.ViewportRows[row];
            Assert.True(expected.Revision == actual.Revision, $"{where} row {row} revision: {expected.Revision} vs {actual.Revision}");
            Assert.True(expected.WrittenColumns == actual.WrittenColumns, $"{where} row {row} written columns: {expected.WrittenColumns} vs {actual.WrittenColumns}");
            Assert.True(expected.WrappedColumns == actual.WrappedColumns, $"{where} row {row} wrapped columns: {expected.WrappedColumns} vs {actual.WrappedColumns}");
            Assert.True(expected.IsWrapped == actual.IsWrapped, $"{where} row {row} wrap bit");

            // Which rows a click reaches the shell's prompt on (OSC 133 click_events): kept beside the marks, and
            // moved by the end of each write, so it shows a run that was handed over in more pieces than a flush.
            bool expectedClick = expectedBuffer.TryGetPromptClickRow(row, out int expectedWireRow, out _);
            bool actualClick = actualBuffer.TryGetPromptClickRow(row, out int actualWireRow, out _);
            Assert.True(expectedClick == actualClick && expectedWireRow == actualWireRow,
                $"{where} row {row} prompt click: {expectedClick}/{expectedWireRow} vs {actualClick}/{actualWireRow}");
        }
    }

    private static string Exported(TerminalBuffer buffer)
    {
        // Images have their own comparison above, and a clock in what they export; so has the start of
        // synchronized output.
        TerminalStateSnapshot state = buffer.ExportState(int.MaxValue, includeImages: false);
        state.LastSyncStartUtcTicks = 0;
        return Encoding.UTF8.GetString(TerminalStateSerializer.ToBytes(state));
    }

    private static (TerminalBuffer, AnsiParser) Run(byte[] bytes, int cols, int rows, int chunk, bool bulk)
    {
        var buffer = new TerminalBuffer(cols, rows) { MaxHistory = 50, BulkAsciiWrite = bulk };
        var parser = new AnsiParser(buffer) { BulkAsciiWrite = bulk };
        ReadOnlySpan<byte> rest = bytes;
        while (!rest.IsEmpty)
        {
            int take = Math.Min(chunk, rest.Length);
            parser.ProcessBytes(rest[..take]);
            rest = rest[take..];
        }

        return (buffer, parser);
    }

    private static string RowText(TerminalBuffer buffer, int row) =>
        new(buffer.ViewportRows[row].Cells.Select(cell => cell.Character).ToArray());

    private static readonly string[] Graphemes =
    {
        "é", "é", "́", "中文", "한", "😊", "👨‍👩‍👧", "‍", "🇺🇸", "🇺", "️", "a️", "#️⃣",
        "؀", " ", "ｆｕｌｌ", "ẍ́", "👍🏽",
    };

    private static readonly string[] Sgr =
    {
        "0", "", "1", "3", "4", "4:3", "4:0", "21", "24", "58;5;196", "58:2::1:2:3", "59", "31", "39", "48;5;22", "49",
        "38;2;1;2;3", "7", "27", "8", "28", "9", "53", "55", "22", "5",
    };

    private static readonly string[] Controls =
    {
        "\r\n", "\r\n", "\r\n", "\n", "\r", "\b", "\t", "\x0e", "\x0f", "\x7f", "\a", "\x0b",
    };

    private static readonly string[] Sequences =
    {
        "\x1b[4h", "\x1b[4l", "\x1b[?7l", "\x1b[?7h", "\x1b[?69h", "\x1b[?69l", "\x1b[2;6s", "\x1b[s", "\x1b[?6h", "\x1b[?6l",
        "\x1b#6", "\x1b#5", "\x1b#3", "\x1b#4", "\x1b[1\"q", "\x1b[0\"q", "\x1b(0", "\x1b(B", "\x1b(A", "\x1b)0", "\x1b)B",
        "\x1bN", "\x1bO", "\x1bn", "\x1b~", "\x1b]8;;http://example.test/a\x1b\\", "\x1b]8;id=x;http://example.test/b\x07", "\x1b]8;;\x1b\\",
        "\x1b[K", "\x1b[1K", "\x1b[2K", "\x1b[J", "\x1b[2J", "\x1b[3X", "\x1b[2P", "\x1b[2@", "\x1b[L", "\x1b[M", "\x1b[S", "\x1b[T",
        "\x1b[3b", "\x1b[40b", "\x1b[2;4r", "\x1b[r", "\x1b[?1049h", "\x1b[?1049l", "\x1b]133;A\x07", "\x1b]133;B\x07",
        "\x1b]133;C\x07", "\x1b]133;D;0\x07", "\x1b]66;s=2;hi\x07", "\x1b]66;w=2;x\x07", "\x1b%@", "\x1b%G", "\x1b[?2l", "\x1b<",
        "\x1b" + "7", "\x1b" + "8", "\x1bM", "\x1b" + "D", "\x1b" + "E", "\x1b" + "c", "\x1b[!p", "\x1b[?45h", "\x1b[?45l", "\x1b[20h", "\x1b[20l",
        "\x1b[1?J", "\x1b[?5h", "\x1b[?2026h", "\x1b[?2026l", "\x1b[?25l", "\x1b[?25h",
        "\x1b]133;A;click_events=1\x07", "\x1b]133;A;click_events=2\x07", "\x1b]133;A;k=s\x07", "\x1b]133;A;click_events=1\x07",
    };

    internal static byte[] RandomStream(Random rng, int tokens)
    {
        var text = new StringBuilder();
        var raw = new List<byte>();
        void FlushText()
        {
            raw.AddRange(Encoding.UTF8.GetBytes(text.ToString()));
            text.Clear();
        }

        for (int i = 0; i < tokens; i++)
        {
            int roll = rng.Next(100);
            if (roll < 40)
            {
                int length = rng.Next(1, rng.Next(4) == 0 ? 60 : 12);
                for (int c = 0; c < length; c++) text.Append((char)rng.Next(0x20, 0x7f));
            }
            else if (roll < 52) text.Append(Graphemes[rng.Next(Graphemes.Length)]);
            else if (roll < 64) text.Append(Controls[rng.Next(Controls.Length)]);
            else if (roll < 76) text.Append("\x1b[").Append(Sgr[rng.Next(Sgr.Length)]).Append('m');
            else if (roll < 84)
            {
                // Cursor moves, absolute and relative.
                if (rng.Next(2) == 0) text.Append("\x1b[").Append(rng.Next(1, 8)).Append(';').Append(rng.Next(1, 30)).Append('H');
                else text.Append("\x1b[").Append(rng.Next(0, 5)).Append("ABCD"[rng.Next(4)]);
            }
            else if (roll < 98) text.Append(Sequences[rng.Next(Sequences.Length)]);
            else
            {
                // Bytes that are not UTF-8, and a scalar cut short: the decoder's own corners.
                FlushText();
                raw.Add(new byte[] { 0xff, 0xc3, 0xe4, 0x9b, 0x8e, 0xa9, 0xf0 }[rng.Next(7)]);
            }
        }

        FlushText();
        return raw.ToArray();
    }
}
