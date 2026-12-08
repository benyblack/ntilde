using Ntilde.Mux.Tests.Support;
using Ntilde.Pty;
using Ntilde.VT;

namespace Ntilde.Mux.Tests.Headless;

/// <summary>
/// A snapshot tells a client what only a parser of the whole stream knows: the directory the shell last reported, and
/// where the shell is in its OSC 133 command cycle, with the tracked marks a window's pane would hold at that point.
/// A client that is given the snapshot in place of output (a resync, an attach) brings its own state in step from it.
/// </summary>
public sealed class HeadlessShellStateSnapshotTests
{
    private const string PromptStart = "\u001b]133;A\u0007";
    private const string PromptEnd = "\u001b]133;B\u0007";
    private const string Accepted = "\u001b]133;C\u0007";

    private static (HeadlessTerminalSession Mux, ScriptedTerminalSession Fake) NewSession()
    {
        var fake = new ScriptedTerminalSession(new TerminalSessionRequest("scripted", string.Empty, string.Empty, 80, 24, null, false, null));
        var mux = new HeadlessTerminalSession(Guid.NewGuid(), fake, new HeadlessSessionOptions
        {
            Command = "scripted",
            Title = "t",
            Cols = 80,
            Rows = 24,
            ForceConPtyFiltering = false,
        });
        return (mux, fake);
    }

    private static async Task<TerminalStateSnapshot> SnapshotAfterAsync(HeadlessTerminalSession mux, ScriptedTerminalSession fake, string output)
    {
        fake.Emit(output);
        await mux.FlushAsync();
        return await mux.InvokeAsync(() => mux.CaptureSnapshot(1000));
    }

    [Fact]
    public async Task A_session_without_shell_integration_reports_no_cycle_and_no_directory()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, "plain output\r\n");

            // No marks and no buffer marks: only the id of the stream, for a client that attaches before the first mark.
            Assert.NotNull(snapshot.Shell!.Stream);
            Assert.Null(snapshot.Shell.Marks);
            Assert.Equal(0L, snapshot.Shell.Sequence);
            Assert.Null(snapshot.WorkingDirectory);
        }
    }

    [Fact]
    public async Task The_snapshot_says_whether_a_title_was_ever_requested_even_an_empty_one()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            Assert.False((await SnapshotAfterAsync(mux, fake, "plain output\r\n")).TitleRequested);
            Assert.True((await SnapshotAfterAsync(mux, fake, "\u001b]2;\u0007")).TitleRequested);
        }
    }

    [Fact]
    public async Task The_snapshot_carries_the_directory_the_shell_last_reported()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, "\u001b]7;file://localhost/srv/one\u0007\u001b]7;file://localhost/srv/two\u0007");

            Assert.Equal(mux.Cwd, snapshot.WorkingDirectory);
            Assert.EndsWith("two", snapshot.WorkingDirectory, StringComparison.Ordinal);
        }
    }

    private static (long Sequence, int Kind, int? ExitCode, long? DurationMs)[] Marks(TerminalShellIntegrationState shell) =>
        shell.Marks!.Select(mark => (mark.Sequence, mark.Kind, mark.ExitCode, mark.DurationMs)).ToArray();

    private const int A = TerminalShellIntegrationState.PhasePrompt;
    private const int B = TerminalShellIntegrationState.PhaseInput;
    private const int C = TerminalShellIntegrationState.PhaseRunning;
    private const int D = TerminalShellIntegrationState.PhaseFinished;

    [Fact]
    public async Task The_snapshot_lists_the_marks_from_prompt_to_prompt_in_order()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot atPrompt = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd);
            TerminalShellIntegrationState shell = atPrompt.Shell!;
            Assert.Equal([(1L, A, null, null), (2L, B, null, null)], Marks(shell));
            Assert.Equal((2L, 0L, null), (shell.Sequence, shell.LostThrough, shell.ExitCode));
            Assert.True(shell.IsAcceptingCommandInput);
            Assert.Equal((0, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.Null(shell.CommandOutputStart);

            // Running: the input window is closed, the command-start mark is kept, and the output region starts on the
            // row below the input line, as a window's pane takes it at C.
            TerminalStateSnapshot running = await SnapshotAfterAsync(mux, fake, "make" + Accepted + "\r\nbuilding\r\n");
            shell = running.Shell!;
            Assert.Equal(C, shell.Marks![^1].Kind);
            Assert.Equal(3L, shell.Sequence);
            Assert.Null(shell.ExitCode);
            Assert.False(shell.IsAcceptingCommandInput);
            Assert.Equal((0, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.Equal((1, 0), (shell.CommandOutputStart!.Row, shell.CommandOutputStart.Column));

            // Finished: the exit code and duration of that command, and no marks (a pane drops both at D).
            TerminalStateSnapshot finished = await SnapshotAfterAsync(mux, fake, "\u001b]133;D;2;1500\u0007");
            shell = finished.Shell!;
            Assert.Equal((4L, D, 2, 1500L), Marks(shell)[^1]);
            Assert.Equal(2, shell.ExitCode);
            Assert.Null(shell.CommandStart);
            Assert.Null(shell.CommandOutputStart);
            Assert.False(shell.IsAcceptingCommandInput);

            // The next prompt replaces nothing it must keep, and the last command's exit code stays.
            TerminalStateSnapshot nextPrompt = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd);
            shell = nextPrompt.Shell!;
            Assert.Equal([(1L, A), (2L, B), (3L, C), (4L, D), (5L, A), (6L, B)], Marks(shell).Select(m => (m.Sequence, m.Kind)));
            Assert.Equal(2, shell.ExitCode);
            Assert.Equal((2, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.True(shell.IsAcceptingCommandInput);

            // A second command: the exit code is no longer the first one's.
            TerminalStateSnapshot second = await SnapshotAfterAsync(mux, fake, "ls\r\n" + Accepted);
            Assert.Equal((7L, C), (second.Shell!.Marks![^1].Sequence, second.Shell.Marks[^1].Kind));
            Assert.Null(second.Shell.ExitCode);

            // A D that reports no duration: the session measured the command itself, from its C, so a client that is
            // handed this mark in place of the D does not have to time it to whenever it was resynchronised.
            TerminalStateSnapshot unreported = await SnapshotAfterAsync(mux, fake, "\u001b]133;D;0\u0007");
            TerminalShellLifecycleMark end = unreported.Shell!.Marks![^1];
            Assert.Equal((8L, D, 0), (end.Sequence, end.Kind, end.ExitCode));
            long measured = Assert.NotNull(end.DurationMs);
            Assert.InRange(measured, 0L, 60_000L);

            // A D with no C before it (a shell may send one at every prompt): its own mark, with its own code and no
            // duration, and the code a pane shows as the last one.
            TerminalStateSnapshot bare = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd + "\u001b]133;D;9\u0007");
            shell = bare.Shell!;
            Assert.Equal((D, 9, null), (shell.Marks![^1].Kind, shell.Marks[^1].ExitCode, shell.Marks[^1].DurationMs));
            Assert.Equal(9, shell.ExitCode);
        }
    }

    [Fact]
    public async Task The_marks_name_the_stream_they_count_and_a_second_shell_has_its_own()
    {
        (HeadlessTerminalSession one, ScriptedTerminalSession fakeOne) = NewSession();
        (HeadlessTerminalSession two, ScriptedTerminalSession fakeTwo) = NewSession();
        using (one)
        using (two)
        {
            TerminalStateSnapshot a = await SnapshotAfterAsync(one, fakeOne, PromptStart + "$ " + PromptEnd);
            TerminalStateSnapshot again = await SnapshotAfterAsync(one, fakeOne, "x");
            TerminalStateSnapshot b = await SnapshotAfterAsync(two, fakeTwo, PromptStart + "$ " + PromptEnd);

            Assert.NotNull(a.Shell!.Stream);
            Assert.Equal(a.Shell.Stream, again.Shell!.Stream);
            Assert.NotEqual(a.Shell.Stream, b.Shell!.Stream);
        }
    }

    [Fact]
    public async Task A_bare_D_carries_no_exit_code_and_leaves_the_last_one_as_it_was()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake,
                PromptStart + "$ " + PromptEnd + "x" + Accepted + "\u001b]133;D;4\u0007" + PromptStart + "$ " + PromptEnd + "\u001b]133;D\u0007");

            TerminalShellLifecycleMark bare = snapshot.Shell!.Marks![^1];
            Assert.Equal((D, null, null), (bare.Kind, bare.ExitCode, bare.DurationMs));
            Assert.Equal(4, snapshot.Shell.ExitCode); // a pane keeps the code it had when a D carries none
        }
    }

    [Fact]
    public async Task A_repainted_prompt_does_not_push_the_commands_out_of_the_list()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            string repaints = string.Concat(Enumerable.Repeat(PromptStart + "$ " + PromptEnd, 200));
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake,
                PromptStart + "$ " + PromptEnd + "x" + Accepted + "\u001b]133;D;1\u0007" + repaints);

            TerminalShellIntegrationState shell = snapshot.Shell!;
            Assert.Equal(0L, shell.LostThrough);
            Assert.Equal([C, D, A, B], shell.Marks!.Select(m => m.Kind).Skip(2));
            Assert.Equal(2 + 2 + 400L, shell.Sequence); // every mark is counted, the repeats are not kept
        }
    }

    [Fact]
    public async Task The_list_is_bounded_and_says_how_far_back_it_no_longer_reaches()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            string cycles = string.Concat(Enumerable.Range(0, 50).Select(i => PromptStart + "$ " + PromptEnd + "c" + Accepted + $"\u001b]133;D;{i % 7}\u0007"));
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, cycles);

            TerminalShellIntegrationState shell = snapshot.Shell!;
            Assert.Equal(200L, shell.Sequence);
            Assert.InRange(shell.Marks!.Count, 1, 40);
            Assert.Equal(200L, shell.Marks[^1].Sequence);
            // Every C or D the list no longer holds is numbered at or below LostThrough, and every one it holds above.
            Assert.True(shell.LostThrough > 0);
            Assert.All(shell.Marks.Where(m => m.Kind is C or D), m => Assert.True(m.Sequence > shell.LostThrough));
            Assert.Equal(49 % 7, shell.ExitCode);
        }
    }

    [Fact]
    public async Task The_marks_a_snapshot_carries_are_the_ones_its_importer_ends_with()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            string history = string.Concat(Enumerable.Range(0, 200).Select(i => $"line {i:D3}\r\n"));
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, history + PromptStart + "$ " + PromptEnd + "git status");

            var buffer = new TerminalBuffer(80, 24);
            var parser = new AnsiParser(buffer, forceConPtyFiltering: false) { ImageDecoder = null };
            TerminalStateTransfer.Restore(buffer, parser, TerminalStateSerializer.FromBytes(TerminalStateSerializer.ToBytes(snapshot)));

            ShellIntegrationMark mark = Assert.NotNull(buffer.CommandStartMark);
            Assert.True(buffer.IsAcceptingCommandInput);
            Assert.True(GridQueryReader.TryReadCommandLine(buffer, mark, out GridCommandLine line));
            Assert.Equal("git status", line.Text);
        }
    }
}
