using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;
using Ntilde.Pty;
using Ntilde.VT;

namespace Ntilde.Mux.Tests.Headless;

/// <summary>
/// A snapshot carries the directory the shell last reported (OSC 7), so that a client handed the snapshot in place of the
/// bytes that carried the report (a resync, an attach) shows the directory a pane that parsed them would show.
/// </summary>
public sealed class HeadlessWorkingDirectorySnapshotTests
{
    private static (HeadlessTerminalSession Mux, ScriptedTerminalSession Fake) NewSession(string? startingDirectory = null)
    {
        var fake = new ScriptedTerminalSession(new TerminalSessionRequest("scripted", string.Empty, string.Empty, 80, 24, null, false, null));
        var mux = new HeadlessTerminalSession(Guid.NewGuid(), fake, new HeadlessSessionOptions
        {
            Command = "scripted",
            Title = "t",
            Cols = 80,
            Rows = 24,
            ForceConPtyFiltering = false,
            StartingDirectory = startingDirectory,
            RestoreState = startingDirectory is null ? MuxSessionRestoreState.Live : MuxSessionRestoreState.ShellRestored,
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
    public async Task A_session_that_never_reported_a_directory_carries_none()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            Assert.Null((await SnapshotAfterAsync(mux, fake, "plain output\r\n")).WorkingDirectory);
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
    public async Task A_restored_sessions_starting_directory_is_not_a_reported_directory()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession(startingDirectory: "/srv/seed");
        using (mux)
        {
            // The session list falls back to the seed; the snapshot says only what the stream reported.
            TerminalStateSnapshot none = await SnapshotAfterAsync(mux, fake, "output\r\n");
            Assert.Equal("/srv/seed", mux.Cwd);
            Assert.Null(none.WorkingDirectory);

            // A report equal to the seed is still a report.
            TerminalStateSnapshot reported = await SnapshotAfterAsync(mux, fake, "\u001b]7;file://localhost/srv/seed\u0007");
            Assert.Equal(mux.Cwd, reported.WorkingDirectory);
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
            TerminalStateSnapshot screen = await mux.InvokeAsync(() => mux.CaptureSnapshot(1000, includeImages: false, includeWorkingDirectory: false));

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
            string atLimit = "/" + new string('d', HeadlessTerminalSession.MaxSnapshotDirectoryChars - 1);
            Assert.Equal(atLimit, (await SnapshotAfterAsync(mux, fake, "\u001b]7;file://localhost" + atLimit + "\u0007")).WorkingDirectory);

            string longPath = "/" + new string('d', HeadlessTerminalSession.MaxSnapshotDirectoryChars);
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
            int fits = TerminalStateSerializer.ToBytes(snapshot).Length;
            snapshot.WorkingDirectory = "/" + new string('d', 3000);

            // The limit leaves room for the screen but not for the directory too.
            byte[] json = HeadlessTerminalSession.SerializeWithinLimit(snapshot, fits + 100);
            Assert.True(json.Length <= fits + 100);
            Assert.Null(snapshot.WorkingDirectory);

            // Room for both: the directory stays.
            snapshot.WorkingDirectory = "/srv/ok";
            byte[] kept = HeadlessTerminalSession.SerializeWithinLimit(snapshot, fits + 100_000);
            Assert.Equal("/srv/ok", snapshot.WorkingDirectory);
            Assert.Contains("/srv/ok", System.Text.Encoding.UTF8.GetString(kept), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("/srv/ok")]
    [InlineData("/srv/caf\u00e9/\"quoted\"/back\\slash")]
    [InlineData("/srv/\u65e5\u672c")]
    public async Task The_directory_members_size_is_what_it_adds_to_the_serialized_snapshot(string directory)
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, "output\r\n");
            int without = TerminalStateSerializer.ToBytes(snapshot).Length;
            snapshot.WorkingDirectory = directory;
            int with = TerminalStateSerializer.ToBytes(snapshot).Length;

            Assert.Equal(with - without, HeadlessTerminalSession.WorkingDirectoryMemberBytes(directory));
        }
    }

    [Fact]
    public async Task A_screen_just_over_the_limit_on_its_own_is_not_serialized_again_for_its_directory()
    {
        // An ordinary path is a few dozen bytes: a screen one byte over on its own is not helped by dropping it, and the
        // directory stays (an estimate of six bytes a character would have dropped it, and serialized the screen again).
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, "output\r\n");
            int screenOnly = TerminalStateSerializer.ToBytes(snapshot).Length;
            snapshot.WorkingDirectory = "/srv/ok";

            byte[] json = HeadlessTerminalSession.SerializeWithinLimit(snapshot, screenOnly - 1);
            Assert.True(json.Length > screenOnly - 1);
            Assert.Equal("/srv/ok", snapshot.WorkingDirectory);

            // And one that fits once it is dropped is still sent without it.
            byte[] fits = HeadlessTerminalSession.SerializeWithinLimit(snapshot, screenOnly);
            Assert.Equal(screenOnly, fits.Length);
            Assert.Null(snapshot.WorkingDirectory);
        }
    }

    [Fact]
    public async Task A_screen_over_the_limit_on_its_own_keeps_its_directory_and_is_refused_as_before()
    {
        (HeadlessTerminalSession mux, ScriptedTerminalSession fake) = NewSession();
        using (mux)
        {
            TerminalStateSnapshot snapshot = await SnapshotAfterAsync(mux, fake, "output\r\n");
            int screenOnly = TerminalStateSerializer.ToBytes(snapshot).Length;
            snapshot.WorkingDirectory = "/srv/ok";

            // Dropping the directory cannot make it fit: it is not dropped, and the caller refuses the snapshot as before.
            byte[] json = HeadlessTerminalSession.SerializeWithinLimit(snapshot, screenOnly - 100);
            Assert.True(json.Length > screenOnly - 100);
            Assert.Equal("/srv/ok", snapshot.WorkingDirectory);
        }
    }
}
