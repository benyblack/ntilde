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

    [Fact]
    public void A_prompt_with_a_right_prompt_boundary_is_not_carried_as_a_restored_input_line()
    {
        // The boundary is per-row prompt-part state that is not exported; a restored mark without it would read the
        // right prompt's text as part of the command.
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("\x1b]133;A\a\x1b]133;P\a$ \x1b]133;B\acmd\x1b[30G\x1b]133;P;k=r\aRHS\x1b[6G");
        Assert.True(source.RightPromptBoundaryActiveNoLock());

        TerminalStateSnapshot snapshot = SnapshotOf(source, parser);
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);

        Assert.Null(snapshot.Shell?.CommandStart);
        Assert.Null(target.CommandStartMark);
        Assert.False(target.IsAcceptingCommandInput);
    }

    [Fact]
    public void A_right_prompt_the_shell_paints_after_the_snapshot_is_still_recorded_and_still_ends_the_command_line()
    {
        // The snapshot lands after the B and before the right prompt's P;k=r: the prompt's anchor is not carried, and a
        // restored buffer that ignored the boundary would read "RHS" as the end of the command.
        const string Right = "\x1b[30G\x1b]133;P;k=r\aRHS\x1b[6G";
        (AnsiParser reference, TerminalBuffer whole) = NewPair();
        reference.Process("\x1b]133;A\a\x1b]133;P\a$ \x1b]133;B\acmd");
        reference.Process(Right);
        Assert.True(whole.RightPromptBoundaryActiveNoLock());
        Assert.True(GridQueryReader.TryReadCommandLine(whole, Assert.NotNull(whole.CommandStartMark), out GridCommandLine expected));

        (AnsiParser source, TerminalBuffer sourceBuffer) = NewPair();
        source.Process("\x1b]133;A\a\x1b]133;P\a$ \x1b]133;B\acmd");
        TerminalStateSnapshot snapshot = SnapshotOf(sourceBuffer, source);
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);
        targetParser.Process(Right);

        Assert.True(target.RightPromptBoundaryActiveNoLock());
        Assert.True(GridQueryReader.TryReadCommandLine(target, Assert.NotNull(target.CommandStartMark), out GridCommandLine actual));
        Assert.Equal(expected.Text, actual.Text);
    }

    [Fact]
    public void A_right_prompt_painted_after_the_snapshot_of_a_multiline_prompt_survives_an_edit_at_the_input_row()
    {
        // The prompt's own first line is above the input line: an anchor placed at the input mark would be dropped by an
        // edit that inserts a line there, and the boundary the shell paints next would be read as command text.
        const string Prompt2 = "\x1b]133;A\a\x1b]133;P\ainfo line\r\n$ \x1b]133;B\acmd";
        const string EditThenRight = "\x1b[L\x1b[2;30H\x1b]133;P;k=r\aRHS\x1b[2;6H";
        (AnsiParser reference, TerminalBuffer whole) = NewPair();
        reference.Process(Prompt2);
        reference.Process(EditThenRight);
        Assert.True(whole.RightPromptBoundaryActiveNoLock());

        (AnsiParser source, TerminalBuffer sourceBuffer) = NewPair();
        source.Process(Prompt2);
        TerminalStateSnapshot snapshot = SnapshotOf(sourceBuffer, source);
        Assert.NotNull(snapshot.Shell?.PromptStart);
        Assert.Equal(0, snapshot.Shell!.PromptStart!.Row);
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);
        targetParser.Process(EditThenRight);

        Assert.True(target.RightPromptBoundaryActiveNoLock());
    }

    [Fact]
    public void A_buffer_with_no_prompt_anchor_has_none_restored_and_a_stray_right_prompt_is_not_recorded_in_either()
    {
        // A B with no A before it: the stream does not record a P;k=r that follows, and a restore must not start to.
        const string NoA = "$ \x1b]133;B\acmd";
        const string Right = "\x1b[30G\x1b]133;P;k=r\aRHS\x1b[6G";
        (AnsiParser reference, TerminalBuffer whole) = NewPair();
        reference.Process(NoA);
        reference.Process(Right);
        Assert.False(whole.RightPromptBoundaryActiveNoLock());

        (AnsiParser source, TerminalBuffer sourceBuffer) = NewPair();
        source.Process(NoA);
        TerminalStateSnapshot snapshot = SnapshotOf(sourceBuffer, source);
        Assert.NotNull(snapshot.Shell?.CommandStart);
        Assert.Null(snapshot.Shell!.PromptStart);
        Assert.True(snapshot.Shell.NoPromptStart);
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);
        targetParser.Process(Right);

        Assert.False(target.RightPromptBoundaryActiveNoLock());
    }

    [Fact]
    public void A_snapshot_without_the_prompts_own_anchor_anchors_at_the_input_mark()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("\x1b]133;A\a\x1b]133;P\a$ \x1b]133;B\acmd");
        TerminalStateSnapshot snapshot = SnapshotOf(source, parser);
        snapshot.Shell!.PromptStart = null; // an older daemon
        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, snapshot);
        targetParser.Process("\x1b[30G\x1b]133;P;k=r\aRHS\x1b[6G");

        Assert.True(target.RightPromptBoundaryActiveNoLock());
    }

    [Fact]
    public void A_prompt_without_a_right_prompt_is_still_carried()
    {
        (AnsiParser parser, TerminalBuffer source) = NewPair();
        parser.Process("\x1b]133;A\a\x1b]133;P\a$ \x1b]133;B\acmd");
        Assert.False(source.RightPromptBoundaryActiveNoLock());

        (AnsiParser targetParser, TerminalBuffer target) = NewPair();
        TerminalStateTransfer.Restore(target, targetParser, SnapshotOf(source, parser));

        Assert.NotNull(target.CommandStartMark);
        Assert.True(target.IsAcceptingCommandInput);
    }
}
