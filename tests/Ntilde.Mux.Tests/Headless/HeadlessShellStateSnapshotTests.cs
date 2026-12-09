using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;
using Ntilde.Pty;
using Ntilde.VT;

namespace Ntilde.Mux.Tests.Headless;

/// <summary>
/// A snapshot tells a client what only a parser of the whole stream knows: the directory the shell last reported,
/// whether it asked for a title, and the tracked OSC 133 marks a window's pane would hold at that point. A client that is
/// given the snapshot in place of output (a resync, an attach) brings its own state in step from it.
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
    public async Task A_readScreen_capture_does_not_carry_the_directory_its_reply_carries_itself()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            fake.Emit("\u001b]7;file://localhost/srv/here\u0007");
            await mux.FlushAsync();

            TerminalStateSnapshot attach = await mux.InvokeAsync(() => mux.CaptureSnapshot(1000));
            TerminalStateSnapshot screen = await mux.InvokeAsync(() => mux.CaptureSnapshot(1000, includeImages: false, includeStreamState: false));

            Assert.NotNull(attach.WorkingDirectory);
            Assert.Null(screen.WorkingDirectory);
        }
    }

    [Fact]
    public async Task A_directory_too_long_to_be_worth_the_frame_is_left_out_of_the_snapshot()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot ordinary = await SnapshotAfterAsync(mux, fake, "\u001b]7;file://localhost/srv/ok\u0007");
            Assert.NotNull(ordinary.WorkingDirectory);

            string longPath = "/" + new string('d', HeadlessTerminalSession.MaxSnapshotDirectoryChars + 100);
            TerminalStateSnapshot tooLong = await SnapshotAfterAsync(mux, fake, "\u001b]7;file://localhost" + longPath + "\u0007");
            Assert.Equal(longPath, mux.Cwd);        // the session list still has it
            Assert.Null(tooLong.WorkingDirectory);  // the snapshot does not
        }
    }

    [Fact]
    public async Task A_directory_that_tips_a_snapshot_over_its_limit_is_dropped_not_the_screen()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, "output\r\n");
            snapshot.WorkingDirectory = "/" + new string('d', 3000);
            snapshot.WorkingDirectory = null;
            int fits = TerminalStateSerializer.ToBytes(snapshot).Length;
            snapshot.WorkingDirectory = "/" + new string('d', 3000);

            // The limit leaves room for the screen but not for the directory too.
            byte[] json = HeadlessTerminalSession.SerializeWithinLimit(snapshot, fits + 100);
            Assert.True(json.Length <= fits + 100);
            Assert.Null(snapshot.WorkingDirectory);

            // Room for both: the directory stays.
            snapshot.WorkingDirectory = "/srv/ok";
            byte[] kept = HeadlessTerminalSession.SerializeWithinLimit(snapshot, fits + 100_000);
            Assert.NotNull(snapshot.WorkingDirectory);
            Assert.Contains("/srv/ok", System.Text.Encoding.UTF8.GetString(kept), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_snapshot_that_only_just_fits_sheds_its_optional_metadata_one_piece_at_a_time_and_never_rows()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot Fresh()
            {
                TerminalStateSnapshot snapshot = mux.InvokeAsync(() => mux.CaptureSnapshot(1000)).GetAwaiter().GetResult();
                snapshot.WorkingDirectory = "/srv/here";
                return snapshot;
            }

            fake.Emit("\u001b]2;t\u0007\u001b]7;file://localhost/srv/here\u0007" + PromptStart + "$ " + PromptEnd + "typed");
            await mux.FlushAsync();
            TerminalStateSnapshot full = Fresh();
            Assert.NotNull(full.Shell);
            Assert.NotNull(full.CommandRunning);
            int fullSize = TerminalStateSerializer.ToBytes(full).Length;

            // Room for everything: nothing is shed.
            TerminalStateSnapshot roomy = Fresh();
            HeadlessTerminalSession.SerializeWithinLimit(roomy, fullSize);
            Assert.NotNull(roomy.WorkingDirectory);
            Assert.NotNull(roomy.TitleRequested);
            Assert.NotNull(roomy.Shell);

            // One byte less: the directory goes first.
            TerminalStateSnapshot noDirectory = Fresh();
            HeadlessTerminalSession.SerializeWithinLimit(noDirectory, fullSize - 1);
            Assert.Null(noDirectory.WorkingDirectory);
            Assert.NotNull(noDirectory.Shell);

            // Room for the screen and what the stream said of a running command, not the marks: the marks go first, and a
            // client is still told whether a command runs (omitted would leave it with what it knew, which may be stale).
            TerminalStateSnapshot withRunning = Fresh();
            withRunning.WorkingDirectory = null;
            withRunning.TitleRequested = null;
            withRunning.Shell = null;
            int withRunningSize = TerminalStateSerializer.ToBytes(withRunning).Length;
            TerminalStateSnapshot noMarks = Fresh();
            HeadlessTerminalSession.SerializeWithinLimit(noMarks, withRunningSize);
            Assert.Null(noMarks.Shell);
            Assert.NotNull(noMarks.CommandRunning);

            // Barely room for the screen: every optional piece goes, the rows stay.
            TerminalStateSnapshot bare = Fresh();
            int rowsOnly = TerminalStateSerializer.ToBytes(new Func<TerminalStateSnapshot>(() =>
            {
                TerminalStateSnapshot copy = Fresh();
                copy.WorkingDirectory = null;
                copy.TitleRequested = null;
                copy.Shell = null;
                copy.CommandRunning = null;
                return copy;
            })()).Length;
            byte[] json = HeadlessTerminalSession.SerializeWithinLimit(bare, rowsOnly);
            Assert.True(json.Length <= rowsOnly);
            Assert.Null(bare.Shell);
            Assert.Null(bare.CommandRunning);
            Assert.Equal(full.ScrollbackRowCount, bare.ScrollbackRowCount);
        }
    }

    [Fact]
    public async Task A_snapshot_the_optional_metadata_cannot_bring_under_its_limit_is_not_serialized_again()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            fake.Emit("\u001b]2;t\u0007\u001b]7;file://localhost/srv/here\u0007" + PromptStart + "$ " + PromptEnd + "typed");
            await mux.FlushAsync();
            TerminalStateSnapshot snapshot = await mux.InvokeAsync(() => mux.CaptureSnapshot(1000));
            snapshot.WorkingDirectory = "/srv/here";
            int size = TerminalStateSerializer.ToBytes(snapshot).Length;

            // Over by more than the metadata could weigh (rows and images alone are too big): the answer cannot change by
            // shedding it, so nothing is shed and the payload is serialized once, rather than up to four times on the parse
            // thread. The caller refuses an over-limit snapshot either way.
            int limit = size - HeadlessTerminalSession.OptionalMetadataBound(snapshot) - 1;
            Assert.True(limit > 0, "the test needs a screen larger than the metadata bound");
            byte[] json = HeadlessTerminalSession.SerializeWithinLimit(snapshot, limit);

            Assert.True(json.Length > limit);
            Assert.NotNull(snapshot.WorkingDirectory);
            Assert.NotNull(snapshot.TitleRequested);
            Assert.NotNull(snapshot.Shell);
        }
    }

    [Fact]
    public async Task A_snapshot_that_carries_only_a_title_flag_is_not_serialized_again_when_the_flag_cannot_save_it()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            fake.Emit(string.Concat(Enumerable.Repeat("a long line of output that fills the screen\r\n", 200)));
            await mux.FlushAsync();
            TerminalStateSnapshot snapshot = await mux.InvokeAsync(() => mux.CaptureSnapshot(1000));
            snapshot.WorkingDirectory = null;
            snapshot.Shell = null;
            snapshot.TitleRequested = true;
            int size = TerminalStateSerializer.ToBytes(snapshot).Length;

            // Over by far more than a flag weighs, and a directory is not there to be counted as if it were.
            int limit = size - 10 * 1024;
            Assert.True(limit > 0);
            byte[] json = HeadlessTerminalSession.SerializeWithinLimit(snapshot, limit);

            Assert.True(json.Length > limit);
            Assert.NotNull(snapshot.TitleRequested); // shedding it was not tried: it cannot make the difference
        }
    }

    [Fact]
    public async Task A_readScreen_capture_carries_no_marks_which_its_readers_do_not_use()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            fake.Emit(PromptStart + "$ " + PromptEnd + "typed");
            await mux.FlushAsync();

            TerminalStateSnapshot attach = await mux.InvokeAsync(() => mux.CaptureSnapshot(1000));
            TerminalStateSnapshot screen = await mux.InvokeAsync(() => mux.CaptureSnapshot(1000, includeImages: false, includeStreamState: false));

            Assert.NotNull(attach.Shell);
            Assert.Null(screen.Shell);
            Assert.Null(screen.TitleRequested);
        }
    }

    [Fact]
    public async Task A_restored_sessions_starting_directory_is_not_a_reported_directory()
    {
        var fake = new ScriptedTerminalSession(new TerminalSessionRequest("scripted", string.Empty, string.Empty, 80, 24, null, false, null));
        using var mux = new HeadlessTerminalSession(Guid.NewGuid(), fake, new HeadlessSessionOptions
        {
            Command = "scripted",
            Title = "t",
            Cols = 80,
            Rows = 24,
            ForceConPtyFiltering = false,
            StartingDirectory = "/srv/seed",
            RestoreState = MuxSessionRestoreState.ShellRestored,
        });

        // The session list falls back to the seed; the snapshot says only what the stream reported.
        TerminalStateSnapshot none = await SnapshotAfterAsync(mux, fake, "output\r\n");
        Assert.Equal("/srv/seed", mux.Cwd);
        Assert.Null(none.WorkingDirectory);

        // A report equal to the seed is still a report.
        TerminalStateSnapshot reported = await SnapshotAfterAsync(mux, fake, "\u001b]7;file://localhost/srv/seed\u0007");
        Assert.Equal(mux.Cwd, reported.WorkingDirectory);
    }

    [Fact]
    public async Task The_snapshots_tracked_marks_follow_the_cycle_as_a_panes_buffer_keeps_them()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot atPrompt = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd);
            TerminalShellIntegrationState shell = atPrompt.Shell!;
            Assert.True(shell.IsAcceptingCommandInput);
            Assert.Equal((0, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.Null(shell.CommandOutputStart);

            // Running: the input window is closed, the command-start mark is kept, and the output region starts on the
            // row below the input line, as a window's pane takes it at C.
            TerminalStateSnapshot running = await SnapshotAfterAsync(mux, fake, "make" + Accepted + "\r\nbuilding\r\n");
            shell = running.Shell!;
            Assert.False(shell.IsAcceptingCommandInput);
            Assert.Equal((0, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.Equal((1, 0), (shell.CommandOutputStart!.Row, shell.CommandOutputStart.Column));

            // Finished: no marks (a pane drops both at D).
            TerminalStateSnapshot finished = await SnapshotAfterAsync(mux, fake, "\u001b]133;D;2;1500\u0007");
            Assert.Null(finished.Shell);

            // The next prompt: its own mark.
            TerminalStateSnapshot nextPrompt = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd);
            shell = nextPrompt.Shell!;
            Assert.Equal((2, 2), (shell.CommandStart!.Row, shell.CommandStart.Column));
            Assert.True(shell.IsAcceptingCommandInput);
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

    [Fact]
    public async Task The_snapshot_says_a_command_is_running_between_its_C_and_its_D_and_not_before_a_prompt_or_after_it()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            // Before any prompt: the input window is closed, and nothing runs.
            // Said, not left out: a client leaves what it knows alone for a snapshot that does not say.
            Assert.False((await SnapshotAfterAsync(mux, fake, "banner\r\n")).CommandRunning);

            Assert.False((await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd + "ls")).CommandRunning);
            Assert.True((await SnapshotAfterAsync(mux, fake, Accepted + "\r\nout\r\n")).CommandRunning);

            // A prompt the shell starts without the D of what ran before it: no command runs at a prompt, as a pane that parsed
            // the stream sees; on the alternate screen a B opens no window and says nothing of what runs.
            Assert.True((await SnapshotAfterAsync(mux, fake, "\r\nmore\r\n")).CommandRunning);
            Assert.True((await SnapshotAfterAsync(mux, fake, "\u001b[?1049h" + PromptStart + "$ " + PromptEnd + "\u001b[?1049l")).CommandRunning);
            TerminalStateSnapshot nextPrompt = await SnapshotAfterAsync(mux, fake, PromptStart + "$ " + PromptEnd);
            Assert.False(nextPrompt.CommandRunning);
            Assert.True(nextPrompt.Shell!.IsAcceptingCommandInput);
            await SnapshotAfterAsync(mux, fake, Accepted + "\r\nout\r\n");

            // Between the D and the next prompt's B: the window is closed again, and nothing runs.
            TerminalStateSnapshot between = await SnapshotAfterAsync(mux, fake, "\u001b]133;D;0\u0007");
            Assert.False(between.CommandRunning);
        }
    }
}
