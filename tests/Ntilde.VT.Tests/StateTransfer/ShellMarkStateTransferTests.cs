using System;
using System.Linq;
using System.Text;
using Ntilde.VT;
using Xunit;

namespace Ntilde.VT.Tests.StateTransfer;

/// <summary>
/// The tracked OSC 133 marks travel in a snapshot as rows of the snapshot and are anchored again in the importer's own
/// numbering and scrollback generation, so a buffer restored at a prompt has that prompt's mark; and a wholesale import
/// changes <see cref="TerminalBuffer.ContentEpoch"/>, which a selection is checked against.
/// </summary>
public class ShellMarkStateTransferTests
{
    private const string Prompt = "\u001b]133;A\u0007prompt$ \u001b]133;B\u0007";

    private static (AnsiParser Parser, TerminalBuffer Buffer) NewPair(int cols = 80, int rows = 24, int maxHistory = 10_000)
    {
        var buffer = new TerminalBuffer(cols, rows) { MaxHistory = maxHistory };
        var parser = new AnsiParser(buffer, forceConPtyFiltering: false) { ImageDecoder = null };
        return (parser, buffer);
    }

    private static TerminalStateSnapshot SnapshotOf(TerminalBuffer buffer, AnsiParser parser, int maxScrollbackRows = int.MaxValue)
    {
        TerminalStateSnapshot snapshot = buffer.ExportState(maxScrollbackRows);
        snapshot.Parser = parser.ExportState();
        return snapshot;
    }

    private static string Lines(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"line {i:D4}\r\n"));

    /// <summary>The text of the row a mark names, read the way a mark's readers address it.</summary>
    private static string MarkedRowText(TerminalBuffer buffer, ShellIntegrationMark mark)
    {
        buffer.Lock.EnterReadLock();
        try
        {
            int row = checked((int)(mark.AbsoluteRow - buffer.Scrollback.TotalRowsEvicted));
            var text = new StringBuilder();
            for (int col = 0; col < buffer.Cols; col++)
            {
                char c = buffer.GetCellAbsolute(col, row).Character;
                text.Append(c == '\0' ? ' ' : c);
            }

            return text.ToString().TrimEnd();
        }
        finally
        {
            buffer.Lock.ExitReadLock();
        }
    }

    /// <summary>As the view copies: the epoch is compared, and the rows read, under one hold of the read lock.</summary>
    private static string SelectedText(SelectionState selection, TerminalBuffer buffer)
    {
        buffer.Lock.EnterReadLock();
        try { return selection.GetSelectedText(buffer); }
        finally { buffer.Lock.ExitReadLock(); }
    }

    private static void AssertAnchoredIn(TerminalBuffer buffer, ShellIntegrationMark mark)
    {
        Assert.Equal(buffer.Scrollback.Generation, mark.Generation);
        Assert.Equal(buffer.Scrollback.TotalRowsEvicted + mark.Row, mark.AbsoluteRow);
    }

    [Fact]
    public void A_restore_at_a_prompt_has_that_prompts_mark_and_an_open_input_window()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Lines(100) + Prompt + "ls -l");
        ShellIntegrationMark sourceMark = Assert.NotNull(source.CommandStartMark);

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        ShellIntegrationMark mark = Assert.NotNull(target.CommandStartMark);
        Assert.True(target.IsAcceptingCommandInput);
        Assert.Equal((sourceMark.Row, sourceMark.Column, false), (mark.Row, mark.Column, mark.IsAltScreen));
        AssertAnchoredIn(target, mark);
        Assert.NotEqual(sourceMark.Generation, mark.Generation); // the exporter's epoch means nothing here, and is not what came across
        Assert.Equal("prompt$ ls -l", MarkedRowText(target, mark));
        Assert.True(GridQueryReader.TryReadCommandLine(target, mark, out GridCommandLine line));
        Assert.Equal("ls -l", line.Text);
    }

    [Fact]
    public void A_mark_is_counted_from_the_first_row_the_snapshot_carries()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Lines(300) + Prompt);
        ShellIntegrationMark sourceMark = Assert.NotNull(source.CommandStartMark);

        // Only the newest 50 history rows are exported: every row the snapshot does carry moves up by the rest.
        TerminalStateSnapshot snapshot = SnapshotOf(source, parser, maxScrollbackRows: 50);
        Assert.True(snapshot.ScrollbackRowsDropped > 0);
        Assert.Equal(sourceMark.Row - snapshot.ScrollbackRowsDropped, snapshot.Shell!.CommandStart!.Row);

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);

        ShellIntegrationMark mark = Assert.NotNull(target.CommandStartMark);
        AssertAnchoredIn(target, mark);
        Assert.Equal("prompt$", MarkedRowText(target, mark));
    }

    [Fact]
    public void A_mark_moves_with_the_rows_the_importers_history_could_not_keep()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Lines(300) + Prompt);

        (AnsiParser targetParser, TerminalBuffer target) = NewPair(maxHistory: 40);
        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        Assert.True(target.Scrollback.Count < source.Scrollback.Count);
        ShellIntegrationMark mark = Assert.NotNull(target.CommandStartMark);
        AssertAnchoredIn(target, mark);
        Assert.Equal("prompt$", MarkedRowText(target, mark));
    }

    [Fact]
    public void A_mark_on_a_line_the_snapshot_does_not_carry_is_left_out()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Prompt + "make\r\n\u001b]133;C\u0007" + Lines(300)); // the input line is 300 rows up, running
        Assert.NotNull(source.CommandStartMark);

        TerminalStateSnapshot snapshot = SnapshotOf(source, parser, maxScrollbackRows: 50);
        Assert.Null(snapshot.Shell);

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        targetParser.Process(Prompt);
        TerminalStateTransfer.Restore(target, targetParser, snapshot);

        Assert.Null(target.CommandStartMark);
        Assert.False(target.IsAcceptingCommandInput);
    }

    [Fact]
    public void The_output_region_mark_travels_too()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Lines(40) + Prompt + "make\r\n");
        // The host takes the region's start at C; the buffer only keeps it (TerminalPane, HeadlessTerminalSession).
        Assert.True(CommandOutputReader.TryCaptureOutputStart(source, source.CommandStartMark, out ShellIntegrationMark outputStart));
        source.CommandOutputStartMark = outputStart;
        parser.Process("\u001b]133;C\u0007first line of output\r\nsecond\r\n");

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        ShellIntegrationMark restored = Assert.NotNull(target.CommandOutputStartMark);
        AssertAnchoredIn(target, restored);
        Assert.False(target.IsAcceptingCommandInput); // C closed the window, and the snapshot says so
        Assert.True(CommandOutputReader.TryReadOutputTail(source, outputStart, out string expected));
        Assert.True(CommandOutputReader.TryReadOutputTail(target, restored, out string tail));
        Assert.Equal(expected, tail);
    }

    [Fact]
    public void An_output_region_whose_first_rows_the_snapshot_does_not_carry_starts_at_its_first_row()
    {
        // The command is still running and its tail is in the snapshot: the region's readers take an aged-out start
        // as the oldest surviving row, so the mark is kept there. The command-input mark names a line that is gone.
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Prompt + "make");
        Assert.True(CommandOutputReader.TryCaptureOutputStart(source, source.CommandStartMark, out ShellIntegrationMark outputStart));
        source.CommandOutputStartMark = outputStart;
        parser.Process("\u001b]133;C\u0007\r\n" + Lines(300) + "the tail");

        TerminalStateSnapshot snapshot = SnapshotOf(source, parser, maxScrollbackRows: 50);
        Assert.Null(snapshot.Shell!.CommandStart);
        Assert.Equal((0, 0), (snapshot.Shell.CommandOutputStart!.Row, snapshot.Shell.CommandOutputStart.Column));

        (AnsiParser targetParser, TerminalBuffer target) = NewPair(maxHistory: 20); // and keeps fewer rows still
        TerminalStateTransfer.Restore(target, targetParser, snapshot);

        Assert.Null(target.CommandStartMark);
        ShellIntegrationMark restored = Assert.NotNull(target.CommandOutputStartMark);
        Assert.Equal((0, 0), (restored.Row, restored.Column));
        AssertAnchoredIn(target, restored);
        Assert.True(CommandOutputReader.TryReadOutputTail(target, restored, out string tail));
        Assert.EndsWith("the tail", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mark_taken_on_the_alternate_screen_stays_an_alternate_screen_mark()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Lines(60) + "\u001b[?1049h\u001b[5;3H\u001b]133;B\u0007");
        ShellIntegrationMark sourceMark = Assert.NotNull(source.CommandStartMark);
        Assert.True(sourceMark.IsAltScreen);

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        ShellIntegrationMark mark = Assert.NotNull(target.CommandStartMark);
        Assert.Equal((sourceMark.Row, sourceMark.Column, true), (mark.Row, mark.Column, mark.IsAltScreen));
        Assert.Equal(target.Scrollback.Generation, mark.Generation);
        Assert.False(target.IsAcceptingCommandInput); // never opened onto the alternate screen
    }

    [Fact]
    public void A_mark_the_importer_cannot_place_is_dropped_not_refused()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Prompt);
        TerminalStateSnapshot snapshot = SnapshotOf(source, parser);
        snapshot.Shell!.CommandStart = new TerminalShellMarkState { Row = 10_000, Column = 500 };

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);

        Assert.Null(target.CommandStartMark);
    }

    [Fact]
    public void The_serialized_snapshot_carries_the_marks_and_one_without_any_is_what_it_always_was()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("no shell integration here\r\n");
        string plain = Encoding.UTF8.GetString(TerminalStateSerializer.ToBytes(SnapshotOf(source, parser)));
        Assert.DoesNotContain("\"shell\"", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("\"cwd\"", plain, StringComparison.Ordinal);

        parser.Process(Prompt);
        TerminalStateSnapshot snapshot = SnapshotOf(source, parser);
        TerminalShellIntegrationState shell = snapshot.Shell!;
        snapshot.WorkingDirectory = "/srv/app";

        TerminalStateSnapshot read = TerminalStateSerializer.FromBytes(TerminalStateSerializer.ToBytes(snapshot));

        TerminalShellIntegrationState readShell = read.Shell!;
        Assert.Equal((shell.CommandStart!.Row, shell.CommandStart.Column), (readShell.CommandStart!.Row, readShell.CommandStart.Column));
        Assert.True(readShell.IsAcceptingCommandInput);
        Assert.Equal("/srv/app", read.WorkingDirectory);
    }

    [Fact]
    public void An_import_changes_the_content_epoch_and_ordinary_output_does_not()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Lines(30));
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        long before = target.ContentEpoch;

        targetParser.Process(Lines(30));
        target.Resize(100, 30);
        Assert.Equal(before, target.ContentEpoch);

        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));
        Assert.NotEqual(before, target.ContentEpoch);
    }

    [Fact]
    public void A_selection_made_before_an_import_reads_nothing_from_the_rows_that_replaced_its_own()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("what the daemon holds\r\n");
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        targetParser.Process("what was selected\r\n");

        var selection = new SelectionState { Start = (0, 0), End = (0, 16), IsActive = true, ContentEpoch = target.ContentEpoch };
        Assert.Equal("what was selected", SelectedText(selection, target));

        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        // The same coordinates now hold the daemon's text; the selection was not made on it.
        Assert.False(selection.IsCurrentFor(target));
        Assert.Equal(string.Empty, SelectedText(selection, target));

        var fresh = new SelectionState { Start = (0, 0), End = (0, 20), IsActive = true, ContentEpoch = target.ContentEpoch };
        Assert.Equal("what the daemon holds", SelectedText(fresh, target));
    }

    [Fact]
    public void A_selection_is_drawn_only_on_the_rows_it_was_made_on()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("what the daemon holds\r\n");
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        targetParser.Process("what was selected\r\n");
        var made = new SelectionState { Start = (0, 0), End = (0, 16), IsActive = true, ContentEpoch = target.ContentEpoch };

        RenderSnapshotRequest Request(SelectionState selection) => new()
        {
            ViewportRows = target.Rows,
            ViewportCols = target.Cols,
            Selection = selection,
            SelectionRelativeToViewport = true,
        };

        using (var drawn = target.CaptureRenderSnapshot(Request(made), out _)) Assert.True(drawn.SelectionRows.Length > 0);

        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        // The restored rows are not the ones it named: not drawn. One made on the restored rows is.
        using (var stale = target.CaptureRenderSnapshot(Request(made), out _)) Assert.Equal(0, stale.SelectionRows.Length);
        var fresh = new SelectionState { Start = (0, 0), End = (0, 16), IsActive = true, ContentEpoch = target.ContentEpoch };
        using (var current = target.CaptureRenderSnapshot(Request(fresh), out _)) Assert.True(current.SelectionRows.Length > 0);
    }

    [Fact]
    public void A_command_input_mark_one_row_past_the_buffer_is_refused_and_an_output_region_there_is_kept()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Prompt + "cmd" + "\u001b]133;C\u0007");
        TerminalStateSnapshot snapshot = SnapshotOf(source, parser);
        TerminalShellIntegrationState shell = snapshot.Shell ?? new TerminalShellIntegrationState();
        snapshot.Shell = shell;
        int pastTheEnd = snapshot.ScrollbackRowCount + snapshot.Rows;
        shell.CommandStart = new TerminalShellMarkState { Row = pastTheEnd, Column = 0 };
        shell.CommandOutputStart = new TerminalShellMarkState { Row = pastTheEnd, Column = 0 };

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);

        Assert.Null(target.CommandStartMark);            // no prompt cell there
        Assert.NotNull(target.CommandOutputStartMark);   // an output region may start below the bottom row
    }

    [Fact]
    public void A_selection_copy_keeps_its_epoch_and_does_not_follow_the_original()
    {
        var selection = new SelectionState { Start = (0, 1), End = (2, 3), IsActive = true, ContentEpoch = 4 };

        SelectionState copy = selection.Copy();
        selection.Clear();

        Assert.True(copy.IsActive);
        Assert.Equal(((0, 1), (2, 3), (long?)4), (copy.Start, copy.End, copy.ContentEpoch));
    }

    [Fact]
    public void A_negative_snapshot_row_is_refused_and_not_clamped_to_row_zero()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process(Prompt + "cmd" + "\u001b]133;C\u0007");
        TerminalStateSnapshot snapshot = SnapshotOf(source, parser);
        TerminalShellIntegrationState shell = snapshot.Shell ?? new TerminalShellIntegrationState();
        snapshot.Shell = shell;
        shell.CommandOutputStart = new TerminalShellMarkState { Row = -1, Column = 0 };

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);

        Assert.Null(target.CommandOutputStartMark);
    }
}
