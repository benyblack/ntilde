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

            Assert.Null(snapshot.Shell);
            Assert.Null(snapshot.WorkingDirectory);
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

    [Fact]
    public async Task The_cycle_follows_the_marks_from_prompt_to_prompt()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot atPrompt = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd);
            TerminalShellIntegrationState shell = atPrompt.Shell!;
            Assert.Equal((TerminalShellIntegrationState.PhaseInput, 0L, null, null), (shell.Phase, shell.Commands, shell.ExitCode, shell.DurationMs));
            Assert.True(shell.IsAcceptingCommandInput);
            Assert.Equal((0, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.Null(shell.CommandOutputStart);

            // Running: the input window is closed, the command-start mark is kept, and the output region starts on the
            // row below the input line, as a window's pane takes it at C.
            TerminalStateSnapshot running = await SnapshotAfterAsync(mux, fake, "make" + Accepted + "\r\nbuilding\r\n");
            shell = running.Shell!;
            Assert.Equal((TerminalShellIntegrationState.PhaseRunning, 1L, null), (shell.Phase, shell.Commands, shell.ExitCode));
            Assert.False(shell.CommandFinished);
            Assert.False(shell.IsAcceptingCommandInput);
            Assert.Equal((0, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.Equal((1, 0), (shell.CommandOutputStart!.Row, shell.CommandOutputStart.Column));

            // Finished: the exit code and duration of that command, and no marks (a pane drops both at D).
            TerminalStateSnapshot finished = await SnapshotAfterAsync(mux, fake, "\u001b]133;D;2;1500\u0007");
            shell = finished.Shell!;
            Assert.Equal((TerminalShellIntegrationState.PhaseFinished, 1L, 2, 1500L), (shell.Phase, shell.Commands, shell.ExitCode, shell.DurationMs));
            Assert.Equal(1L, shell.Finishes);
            Assert.Null(shell.CommandStart);
            Assert.Null(shell.CommandOutputStart);
            Assert.False(shell.IsAcceptingCommandInput);

            // The next prompt: its own mark, and still the last command's exit code.
            TerminalStateSnapshot nextPrompt = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd);
            shell = nextPrompt.Shell!;
            Assert.Equal((TerminalShellIntegrationState.PhaseInput, 1L, 2), (shell.Phase, shell.Commands, shell.ExitCode));
            Assert.Equal((2, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.True(shell.IsAcceptingCommandInput);

            // A second command: the count goes up and the exit code is no longer the first one's.
            TerminalStateSnapshot second = await SnapshotAfterAsync(mux, fake, "ls\r\n" + Accepted);
            shell = second.Shell!;
            Assert.Equal((TerminalShellIntegrationState.PhaseRunning, 2L, null, null), (shell.Phase, shell.Commands, shell.ExitCode, shell.DurationMs));

            // A D that reports no duration: the session measured the command itself, from its C, so a client that is
            // handed this state in place of the D does not have to time it to whenever it was resynchronised.
            TerminalStateSnapshot unreported = await SnapshotAfterAsync(mux, fake, "\u001b]133;D;0\u0007");
            shell = unreported.Shell!;
            Assert.Equal((2L, 2L, 0, true, 0), (shell.Commands, shell.Finishes, shell.ExitCode, shell.CommandFinished, shell.CommandExitCode));
            long measured = Assert.NotNull(shell.DurationMs);
            Assert.InRange(measured, 0L, 60_000L);

            // A D with no C before it (a shell may send one at every prompt): counted on its own and the latest
            // completion, but it does not replace the result of the command before it.
            TerminalStateSnapshot bare = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd + "\u001b]133;D;9\u0007");
            shell = bare.Shell!;
            Assert.Equal((2L, 3L, 9), (shell.Commands, shell.Finishes, shell.ExitCode));
            Assert.Equal((true, 0, measured), (shell.CommandFinished, shell.CommandExitCode, shell.DurationMs));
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
