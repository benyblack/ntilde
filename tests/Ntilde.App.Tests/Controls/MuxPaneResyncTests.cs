using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Ntilde.CommandAssist.ShellIntegration.Contracts;
using Ntilde.CommandAssist.ShellIntegration.Runtime;
using Ntilde.Controls;
using Ntilde.Mux;
using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;
using Ntilde.Shell;
using Ntilde.Shell.Mux;
using Ntilde.Tests;
using Ntilde.Tests.Shell.Mux;
using Ntilde.VT;
using Ntilde.VT.Tests.StateTransfer;
using Xunit;

namespace Ntilde.Tests.Controls;

/// <summary>
/// A pane that its daemon resynchronised by snapshot (Phase 1 spec §7, "Resync instead of a drop") did not parse the
/// output in between. What only its parser's callbacks set - the tab title, the working directory, the OSC 133 command
/// cycle and the prompt's mark - must end where it would be had the pane parsed every byte, and a plain reattach, which
/// is the same restore, must do the same.
/// </summary>
/// <remarks>
/// The resyncs here are real: a <see cref="MuxServer"/> with a small send budget, and the pane's delivery thread held
/// in an output handler until the test lets it go, so the daemon parses what the pane is never sent.
/// </remarks>
public sealed class MuxPaneResyncTests : IDisposable
{
    private const string PromptStart = "\u001b]133;A\u0007";
    private const string PromptEnd = "\u001b]133;B\u0007";
    private const string Accepted = "\u001b]133;C\u0007";

    private readonly MuxTestHost _mux = new(
        new MuxServerOptions { ClientSendBudgetBytes = 64 * 1024, ForceConPtyFiltering = false }, pipeCapacityBytes: 16 * 1024);
    private readonly MuxConnectionHost _host;
    private readonly MuxTerminalSessionFactory _factory;
    private readonly ManualResetEventSlim _gate = new(true);
    private TerminalPane? _pane;
    private Avalonia.Controls.Window? _window;

    public MuxPaneResyncTests()
    {
        _host = new MuxConnectionHost(ct => MuxClient.ConnectAsync(_mux.Listener.Connect(), null, ct), "test", null);
        _factory = new MuxTerminalSessionFactory(_host, new RecordingSessionFactory(new FakeTerminalSession()), null);
    }

    public void Dispose()
    {
        _gate.Set(); // never leave the delivery thread held
        if (_window is not null)
        {
            _window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        _pane?.Dispose();
        _host.Dispose();
        _mux.Dispose();
        _gate.Dispose();
    }

    private static void PumpUntil(Func<bool> condition, string because, bool runJobs = true, int timeoutMs = 20_000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Timed out waiting until {because}.");
            if (runJobs) Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
    }

    private static T OffThread<T>(Func<Task<T>> work) => Task.Run(work).GetAwaiter().GetResult();

    private MuxClientSession StartPane(bool commandAssist = false)
    {
        _pane = new TerminalPane();
        if (commandAssist)
        {
            // Command Assist on, shell integration on (the default): what a user has.
            _pane.CommandAssistServices = TestCommandAssistServices.Instance;
            _pane.ApplySettings(new TerminalSettings { CommandAssistEnabled = true, CommandAssistHistoryEnabled = true });
        }
        else
        {
            PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        }

        _pane.SessionFactory = _factory;
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        var session = Assert.IsType<MuxClientSession>(_pane.Session);
        PumpUntil(() => session.IsAttached, "the pane attached");
        Settle(session.Id); // the attach's own snapshot has been delivered: a test that injects one does not race it
        HoldDeliveryAtTheGate(session);
        return session;
    }

    /// <summary>After the pane's own handler: the delivery thread parses a chunk, then waits here while the gate is closed.</summary>
    private void HoldDeliveryAtTheGate(MuxClientSession session) =>
        session.OutputBytesReceived += _ => _gate.Wait(TimeSpan.FromSeconds(60));

    private void Settle(Guid id)
    {
        MuxClient client = _host.CurrentClient!;
        Task.Run(() => _mux.SettleAsync(id, client)).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }

    private void Emit(Guid id, string output)
    {
        _mux.Fake(id).Emit(output);
        HeadlessTerminalSession m = _mux.Mux(id);
        Task.Run(() => m.FlushAsync()).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Makes the pane fall a send budget behind, then has the daemon parse <paramref name="skipped"/> while it lags: output
    /// the pane is never sent. The pane's delivery thread is still held when this returns.
    /// </summary>
    private void FloodThenEmitUnseen(Guid id, string skipped)
    {
        HeadlessTerminalSession m = _mux.Mux(id);
        _gate.Reset();
        for (int i = 0; i < 4000; i++) // ~400 KiB against a 64 KiB budget and a 16 KiB pipe
        {
            _mux.Fake(id).Emit($"\u001b[3{i % 8}m{i:D6}\u001b[0m a line of output that a window parsing more slowly than its daemon falls behind on\r\n");
        }

        Task.Run(() => m.FlushAsync()).GetAwaiter().GetResult();
        Assert.Equal(1, OffThread(() => m.LaggingSubscribersForTestAsync()));
        Emit(id, skipped);
    }

    private void ReleaseAndSettle(MuxClientSession session)
    {
        _gate.Set();
        Settle(session.Id);
        // The catch-up resync is posted to the control queue, which the settle does not fence: wait for it.
        PumpUntil(() => session.ResyncCount >= 1, "the requested resync was applied");
        // The count goes up before the snapshot handler runs: a further settle waits out the delivery that is applying it.
        Settle(session.Id);
        Assert.Equal(1, session.ResyncCount);
    }

    [AvaloniaFact]
    public void A_resync_brings_the_title_the_directory_and_the_prompt_to_where_the_daemon_is()
    {
        MuxClientSession s = StartPane();
        HeadlessTerminalSession m = _mux.Mux(s.Id);

        // What the pane parses itself: a title, a directory, a prompt and a command line typed at it.
        Emit(s.Id, "\u001b]2;before the flood\u0007\u001b]7;file://localhost/srv/before\u0007" + PromptStart + "$ " + PromptEnd + "one");
        Settle(s.Id);
        Assert.Equal("before the flood", _pane!.CurrentOscTitle);
        string before = _pane.CurrentWorkingDirectory!;
        Assert.Equal(m.Cwd, before);

        // What it never parses: a new title, a new directory, and the next prompt with a command line typed at it.
        int commandStarts = 0;
        _pane.Parser!.OnCommandStarted += _ => commandStarts++;
        FloodThenEmitUnseen(s.Id,
            "\u001b]2;after the flood\u0007\u001b]7;file://localhost/srv/after\u0007\r\n" + PromptStart + "$ " + PromptEnd + "next");
        ReleaseAndSettle(s);

        PumpUntil(() => _pane.CurrentOscTitle == "after the flood", "the tab title followed the daemon");
        Assert.Equal("after the flood", _pane.GetBaseTabTitle());
        Assert.NotEqual(before, m.Cwd);
        Assert.Equal(m.Cwd, _pane.CurrentWorkingDirectory);

        // The prompt the pane now shows has its mark, in the pane's own row numbering: the command line reads back, as
        // Command Assist reads it (the buffer's mark and input window), and the pane heard its B once.
        TerminalBuffer buffer = _pane.Buffer!;
        ShellIntegrationMark mark = Assert.NotNull(buffer.CommandStartMark);
        Assert.Equal(buffer.Scrollback.Generation, mark.Generation);
        Assert.True(buffer.IsAcceptingCommandInput);
        Assert.True(GridQueryReader.TryReadCommandLine(buffer, mark, out GridCommandLine line));
        Assert.Equal("next", line.Text);
        Assert.True(_pane.TryGetGridCommandLine(out GridCommandLine assistLine));
        Assert.Equal("next", assistLine.Text);
        Assert.Equal(1, commandStarts);
        TerminalStateAssert.AssertEquivalent("[after the resync]", m.Buffer, m.Parser, buffer, _pane.Parser!);

        // And the stream goes on from there as if nothing had been skipped.
        Emit(s.Id, "\u001b]2;and on\u0007");
        Settle(s.Id);
        PumpUntil(() => _pane.CurrentOscTitle == "and on", "the pane's own parser went on from the snapshot");
        Assert.Equal(1, s.ResyncCount);
    }

    [AvaloniaFact]
    public void A_resync_at_an_unchanged_prompt_keeps_the_prompt_usable()
    {
        MuxClientSession s = StartPane();

        Emit(s.Id, PromptStart + "$ " + PromptEnd + "typed");
        Settle(s.Id);
        ShellIntegrationMark before = Assert.NotNull(_pane!.Buffer!.CommandStartMark);

        // Output with no marks at all (a background job writing over the prompt), then the line redrawn.
        FloodThenEmitUnseen(s.Id, "\r\u001b[K" + PromptStart + "$ " + PromptEnd + "typed more");
        ReleaseAndSettle(s);

        ShellIntegrationMark mark = Assert.NotNull(_pane.Buffer.CommandStartMark);
        Assert.NotEqual(before, mark); // every row was replaced: the old coordinates are not the prompt's any more
        Assert.True(_pane.Buffer.IsAcceptingCommandInput);
        Assert.True(GridQueryReader.TryReadCommandLine(_pane.Buffer, mark, out GridCommandLine line));
        Assert.Equal("typed more", line.Text);
    }

    [AvaloniaFact]
    public void A_restore_while_a_command_runs_raises_no_prompt_and_keeps_the_output_region()
    {
        MuxClientSession s = StartPane();
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "make");
        Settle(s.Id);
        int commandStarts = 0;
        _pane!.Parser!.OnCommandStarted += _ => commandStarts++;

        // A command that runs at the snapshot: the input window is closed, there is no prompt to anchor, and the output
        // region the daemon took at C comes with the snapshot.
        FloodThenEmitUnseen(s.Id, Accepted + "\r\nbuilding\r\n");
        ReleaseAndSettle(s);

        Assert.False(_pane.Buffer!.IsAcceptingCommandInput);
        Assert.NotNull(_pane.Buffer.CommandOutputStartMark);
        Assert.Equal(0, commandStarts);
    }

    [AvaloniaFact]
    public void A_restore_while_a_command_runs_does_not_pair_the_regions_output_with_an_earlier_commands_text()
    {
        MuxClientSession s = StartPane();
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "first" + Accepted + "\r\nout\r\n\u001b]133;D;0\u0007" + PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        _pane!.SetLastRelevantCommandTextForTest("first");

        // The next command's start falls in skipped output and it runs at the snapshot: its text is not the pane's.
        FloodThenEmitUnseen(s.Id, "second" + Accepted + "\r\nbuilding\r\n");
        ReleaseAndSettle(s);

        Assert.NotNull(_pane.Buffer!.CommandOutputStartMark);
        Assert.True(_pane.RestoredCommandTextUnknownForTest); // its end is told so
        Assert.Equal("first", _pane.LastRelevantCommandTextForTest); // what the pane remembers stays, for a failure it already saw

        // The command ends and a restore lands at the next prompt: nothing runs at the snapshot, so nothing is unknown.
        FloodThenEmitUnseen(s.Id, "\u001b]133;D;0\u0007" + PromptStart + "$ " + PromptEnd);
        _gate.Set();
        Settle(s.Id);
        PumpUntil(() => s.ResyncCount >= 2, "the second resync was applied");
        Settle(s.Id);
        Assert.False(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void A_restore_at_a_prompt_keeps_the_text_of_the_last_command()
    {
        MuxClientSession s = StartPane();
        Emit(s.Id, PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        _pane!.SetLastRelevantCommandTextForTest("first");

        FloodThenEmitUnseen(s.Id, "\r" + PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);

        Assert.Equal("first", _pane.LastRelevantCommandTextForTest);
        Assert.False(_pane.RestoredCommandTextUnknownForTest); // nothing runs at a prompt: what starts next is heard starting
    }

    [AvaloniaFact]
    public void A_directory_the_working_directory_callback_posts_is_dropped_when_the_pane_let_go_of_that_session()
    {
        MuxClientSession s = StartPane();
        string? before = _pane!.CurrentWorkingDirectory;

        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/the-old-session" });
        _pane.Dispose(); // the pane lets go of the session before the UI thread gets to the queued update
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(before, _pane.CurrentWorkingDirectory);
    }

    [AvaloniaFact]
    public void A_directory_applied_by_a_restore_is_bound_to_the_session_it_was_restored_for()
    {
        MuxClientSession s = StartPane();
        string? before = _pane!.CurrentWorkingDirectory;

        // The restoring session is not the one the pane has by the time the callback reads it: the update is dropped.
        _pane.RaiseDirectoryAsRestoreForTest(new FakeTerminalSession(), "/srv/the-old-session");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(before, _pane.CurrentWorkingDirectory);

        // And what was dropped is not remembered as reported: a snapshot of the pane's own session with that directory applies.
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/the-old-session" });
        PumpUntil(() => _pane.CurrentWorkingDirectory is { } same && same.EndsWith("the-old-session", StringComparison.Ordinal), "the same directory from the pane's own session applied");

        _pane.RaiseDirectoryAsRestoreForTest(s, "/srv/the-new-session");
        PumpUntil(() => _pane.CurrentWorkingDirectory is { } cwd && cwd.EndsWith("the-new-session", StringComparison.Ordinal), "the pane's own session's directory applied");
    }

    [AvaloniaFact]
    public void The_command_that_runs_at_a_restore_is_told_to_its_failure_insight_as_one_with_no_known_text()
    {
        MuxClientSession s = StartPane();
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "first" + Accepted + "\r\n\u001b]133;D;0\u0007" + PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        Assert.False(_pane!.RestoredCommandTextUnknownForTest); // a command the pane heard start

        // A command that runs at the snapshot, whose start the pane never heard.
        FloodThenEmitUnseen(s.Id, Accepted + "\r\nbuilding\r\n");
        ReleaseAndSettle(s);
        Assert.True(_pane.RestoredCommandTextUnknownForTest);

        // Its end (parsed by the pane itself) consumes that.
        Emit(s.Id, "\u001b]133;D;1\u0007");
        Settle(s.Id);
        Assert.False(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void A_restored_prompt_is_a_prompt_to_Command_Assist_with_its_gate_on()
    {
        MuxClientSession s = StartPane(commandAssist: true);
        _pane!.ArmShellIntegrationTracker();
        Assert.False(_pane.ShellIntegrationObservedForTest); // the pane never heard a mark: the shell sent them while it lagged

        FloodThenEmitUnseen(s.Id, PromptStart + "$ " + PromptEnd + "next");
        ReleaseAndSettle(s);

        // The B the pane raises after the restore is what tells Command Assist the session is instrumented, and the
        // buffer's mark and input window are what it reads the command line from.
        PumpUntil(() => _pane.ShellIntegrationObservedForTest, "Command Assist learned the session is instrumented");
        PumpUntil(() => _pane.TryReadGatedAssistQuerySnapshotForTest() is { } query && query.Text == "next", "the gated query reads the restored command line");
    }

    [AvaloniaFact]
    public void A_selection_does_not_follow_the_view_to_another_buffer()
    {
        StartPane();
        _pane!.TermView.SetSelectionForTest(0, 0, 0, 3);
        Assert.True(_pane.TermView.HasSelection());

        // A reconnect that changes the SIXEL policy replaces the buffer, whose epoch is not this one's identity.
        _pane.TermView.SetBuffer(new TerminalBuffer(80, 24));

        Assert.False(_pane.TermView.HasSelection());
    }

    [AvaloniaFact]
    public void A_frame_with_nothing_selected_allocates_no_selection_and_one_with_a_selection_gets_a_copy()
    {
        StartPane();
        SelectionState none = _pane!.TermView.SelectionForFrame();
        Assert.False(none.IsActive);
        Assert.Same(none, _pane.TermView.SelectionForFrame()); // the same shared instance every frame

        _pane.TermView.SetSelectionForTest(0, 0, 0, 3);
        SelectionState made = _pane.TermView.SelectionForFrame();
        Assert.True(made.IsActive);
        Assert.NotSame(made, _pane.TermView.SelectionForFrame()); // a copy as of now, not the view's own
        Assert.NotSame(none, made);
    }

    [AvaloniaFact]
    public void A_drag_selection_ends_with_the_buffer_it_was_made_on()
    {
        StartPane();
        _pane!.TermView.SetSelectionForTest(0, 0, 0, 3);
        _pane.TermView.BeginEdgeDragForTest();
        Assert.True(_pane.TermView.IsDraggingSelectionForTest);

        _pane.TermView.SetBuffer(new TerminalBuffer(80, 24));

        // No auto-scroll of the new buffer for a selection that is gone.
        Assert.False(_pane.TermView.IsDraggingSelectionForTest);
    }

    [AvaloniaFact]
    public void A_title_longer_than_the_parser_retains_is_not_applied_from_a_snapshot()
    {
        MuxClientSession s = StartPane();
        _pane!.Parser!.Process("\u001b]2;a title\u0007");
        PumpUntil(() => _pane.CurrentOscTitle == "a title", "the pane's own title");

        // The parser's import does not keep it, so the tab and the saved session must not take it either.
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = new string('x', AnsiParser.MaxSavedTitleChars + 1) }, TitleRequested = true });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("a title", _pane.CurrentOscTitle);

        string limit = new('y', AnsiParser.MaxSavedTitleChars);
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = limit }, TitleRequested = true });
        PumpUntil(() => _pane.CurrentOscTitle == limit, "a title at the limit is applied");
    }

    [AvaloniaFact]
    public void A_queued_event_of_a_restore_is_dropped_when_the_pane_let_go_of_that_session()
    {
        MuxClientSession s = StartPane();
        _pane!.ArmShellIntegrationTracker();
        using var held = new ManualResetEventSlim();
        Task barrier = _pane.EnqueueShellEventBarrierForTest(() => Task.Run(() => held.Wait(TimeSpan.FromSeconds(30))));

        // The restore's directory event queues behind the barrier; the pane lets go of the session before it runs.
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/the-old-session" });
        _pane.Dispose();
        held.Set();
        barrier.GetAwaiter().GetResult();
        _pane.EnqueueShellEventBarrierForTest(() => Task.CompletedTask).GetAwaiter().GetResult(); // everything queued has run

        Assert.True(_pane.RestoredEventsDroppedForTest > 0);
    }

    [AvaloniaFact]
    public void A_restore_does_not_wait_on_a_delivery_that_holds_the_buffers_write_lock_and_reports_a_directory()
    {
        // The interleaving a reconnect that reuses the buffer can make: an earlier connection's delivery is parsing (it holds
        // the buffer's write lock) and its OSC 7 callback runs while the new connection's snapshot is waiting for that same
        // lock. A restore that held a lock of the pane's across the import would make the callback wait for it: neither
        // could finish.
        MuxClientSession s = StartPane();
        TerminalBuffer buffer = _pane!.Buffer!;
        var source = new TerminalBuffer(80, 24);
        var sourceParser = new AnsiParser(source, forceConPtyFiltering: false) { ImageDecoder = null };
        sourceParser.Process("what the daemon holds\r\n");
        TerminalStateSnapshot snapshot = source.ExportState(int.MaxValue);
        snapshot.Parser = sourceParser.ExportState();
        snapshot.WorkingDirectory = "/srv/new";

        using var holding = new ManualResetEventSlim();
        using var report = new ManualResetEventSlim();
        Task earlier = Task.Run(() =>
        {
            buffer.EnterBatchWrite();
            try
            {
                holding.Set();
                report.Wait(TimeSpan.FromSeconds(30));
                _pane.Parser!.OnWorkingDirectoryChanged?.Invoke("/srv/earlier");
            }
            finally
            {
                buffer.ExitBatchWrite();
            }
        });
        Assert.True(holding.Wait(TimeSpan.FromSeconds(30)));

        Task restore = Task.Run(() => _pane.HandleMuxSnapshot(s, snapshot));
        var waited = Stopwatch.StartNew();
        while (buffer.Lock.WaitingWriteCount == 0)
        {
            if (waited.ElapsedMilliseconds > 30_000) Assert.Fail("the restore never waited for the buffer's write lock");
            Thread.Sleep(5);
        }

        report.Set(); // the earlier delivery's directory callback runs now
        Assert.True(Task.WhenAll(earlier, restore).Wait(TimeSpan.FromSeconds(30)), "the restore and the earlier delivery deadlocked");
    }

    [AvaloniaFact]
    public void A_restore_of_a_session_the_pane_let_go_of_leaves_the_state_of_the_one_it_has()
    {
        MuxClientSession s = StartPane();
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/current" });
        Assert.EndsWith("current", _pane.StreamWorkingDirectoryForTest, StringComparison.Ordinal);

        // A restore for another session (the one the pane let go of) finds the state is not its own and writes nothing.
        _pane.RaiseDirectoryAsRestoreForTest(new FakeTerminalSession(), "/srv/old");
        Dispatcher.UIThread.RunJobs();

        Assert.EndsWith("current", _pane.StreamWorkingDirectoryForTest, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void A_delayed_restore_of_a_session_whose_state_the_pane_still_caches_writes_nothing_once_the_pane_has_let_go_of_it()
    {
        MuxClientSession s = StartPane();
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/first" }); // the pane caches the session's state
        int reported = 0;
        _pane.Parser!.OnWorkingDirectoryChanged += _ => reported++;

        _pane.Dispose(); // the session is no longer the pane's: a restore still in flight for it is nobody's
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/later", CommandRunning = true });
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, reported);
    }

    [AvaloniaFact]
    public void A_lookup_held_after_the_session_was_checked_does_not_publish_over_its_successors_state()
    {
        MuxClientSession s = StartPane();
        var successor = new FakeTerminalSession();
        object? published = null;
        _pane!.SetStreamLookupHookForTest(() =>
        {
            // The pane follows another session, which finds (and so begins) its own state, while the lookup for the old one
            // is between asking whether its session is the pane's and reading what is published.
            _pane.SetStreamLookupHookForTest(null);
            _pane.SetSessionForTest(successor);
            published = _pane.StreamForTest(successor);
        });

        Assert.Null(_pane.StreamForTest(s));
        Assert.NotNull(published);
        Assert.Same(published, _pane.StreamForTest(successor)); // not replaced by the old session's
        _pane.SetSessionForTest(s);
    }

    [AvaloniaFact]
    public void A_directory_reported_for_a_session_is_not_stored_in_the_tracker_of_the_session_that_replaced_it()
    {
        MuxClientSession s = StartPane();
        _pane!.ArmShellIntegrationTrackerForTest(new ShellLifecycleTracker());
        var successorTracker = new ShellLifecycleTracker();
        var seen = new List<ShellIntegrationEvent>();
        successorTracker.EventObserved += seen.Add;
        var successor = new FakeTerminalSession();

        // The pane lets go of the session and arms the next one's tracker after the callback found its session's state and
        // before it wrote the tracker.
        _pane.SetDirectoryCallbackHookForTest(() =>
        {
            _pane.SetDirectoryCallbackHookForTest(null);
            _pane.SetSessionForTest(successor);
            _pane.ArmShellIntegrationTrackerForTest(successorTracker);
        });
        _pane.RaiseDirectoryAsRestoreForTest(s, "/srv/old");
        successorTracker.HandlePromptReady();

        Assert.NotEmpty(seen);
        Assert.All(seen, e => Assert.Null(e.WorkingDirectory));
        _pane.SetSessionForTest(s);
    }

    [AvaloniaFact]
    public void A_prompt_the_stream_starts_ends_an_unknown_command_text_whose_D_never_came_and_a_restored_prompt_does_not()
    {
        MuxClientSession s = StartPane();
        FloodThenEmitUnseen(s.Id, Accepted + "\r\nbuilding\r\n");
        ReleaseAndSettle(s);
        Assert.True(_pane!.RestoredCommandTextUnknownForTest);

        // The D was lost: the shell's next prompt is the stream saying no command runs.
        Emit(s.Id, PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        Assert.False(_pane.RestoredCommandTextUnknownForTest);

        // The B a restore raises for the prompt it restored is not the stream's: what the snapshot said stands.
        Assert.True(_pane.Buffer!.IsAcceptingCommandInput);
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { CommandRunning = true });
        Assert.True(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void An_alternate_screens_B_is_not_a_prompt_and_leaves_the_unknown_command_text()
    {
        MuxClientSession s = StartPane();
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { CommandRunning = true });
        Assert.True(_pane.RestoredCommandTextUnknownForTest);

        Emit(s.Id, "\u001b[?1049h" + PromptEnd); // a full-screen program that draws a B of its own
        Settle(s.Id);
        Assert.True(_pane.RestoredCommandTextUnknownForTest);

        Emit(s.Id, "\u001b[?1049l" + PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        Assert.False(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void A_live_C_that_supplies_text_ends_an_unknown_command_text_whose_D_and_B_never_came()
    {
        MuxClientSession s = StartPane(commandAssist: true);
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { CommandRunning = true });
        Assert.True(_pane.RestoredCommandTextUnknownForTest);

        Emit(s.Id, "\u001b]133;C;Z2l0IHN0YXR1cw==\u0007"); // the next command's C, with its text, and no D or B between
        Settle(s.Id);
        Assert.False(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void A_live_C_without_text_leaves_the_unknown_command_text()
    {
        MuxClientSession s = StartPane(commandAssist: true);
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { CommandRunning = true });

        Emit(s.Id, Accepted);
        Settle(s.Id);
        Assert.True(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void A_prompt_raised_for_a_restore_does_not_set_the_latch_of_a_pane_that_let_go_of_that_session()
    {
        MuxClientSession s = StartPane(commandAssist: true);
        var successor = new FakeTerminalSession();
        Assert.False(_pane!.ShellIntegrationObservedForTest);

        // A reconnect overtook the restore between its reading the prompt and raising the B.
        _pane.SetSessionForTest(successor);
        _pane.RaiseCommandStartedAsRestoreForTest(s, new ShellIntegrationMark(0, 2, 0, IsAltScreen: false, 0));
        Assert.False(_pane.ShellIntegrationObservedForTest);

        _pane.SetSessionForTest(s); // and what it did not write is not there when the pane is back on the session it was for
        Assert.False(_pane.ShellIntegrationObservedForTest);
        _pane.RaiseCommandStartedAsRestoreForTest(s, new ShellIntegrationMark(0, 2, 0, IsAltScreen: false, 0)); // one for the session the pane has sets it
        Assert.True(_pane.ShellIntegrationObservedForTest);
        _pane.SetSessionForTest(successor); // and is not the successor's
        Assert.False(_pane.ShellIntegrationObservedForTest);
        _pane.SetSessionForTest(s);
    }

    [AvaloniaFact]
    public void A_snapshot_that_does_not_say_whether_a_command_runs_leaves_what_the_pane_knows()
    {
        MuxClientSession s = StartPane();
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { CommandRunning = true });
        Assert.True(_pane.RestoredCommandTextUnknownForTest);

        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot()); // shed to fit the frame, or from an older daemon
        Assert.True(_pane.RestoredCommandTextUnknownForTest);

        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { CommandRunning = false }); // said idle: its D was in skipped output
        Assert.False(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void A_session_that_has_not_run_a_command_has_no_unknown_text_whatever_its_input_window_says()
    {
        // A fresh attach before the first prompt, and a restore between a D and the next B, both have a closed input
        // window with no command running: what starts next is heard starting.
        MuxClientSession s = StartPane();
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot());
        Assert.False(_pane.RestoredCommandTextUnknownForTest);

        Emit(s.Id, PromptStart + "$ " + PromptEnd + "first" + Accepted + "\r\nout\r\n");
        Settle(s.Id);
        FloodThenEmitUnseen(s.Id, "\u001b]133;D;0\u0007"); // the command ended; the next prompt's B has not come
        ReleaseAndSettle(s);
        Assert.False(_pane.Buffer!.IsAcceptingCommandInput);
        Assert.False(_pane.RestoredCommandTextUnknownForTest);
    }

    [AvaloniaFact]
    public void A_copy_that_runs_before_a_resyncs_selection_clear_copies_nothing()
    {
        MuxClientSession s = StartPane();
        Emit(s.Id, "selected text\r\n");
        Settle(s.Id);
        TerminalBuffer buffer = _pane!.Buffer!;
        _pane.TermView.SetSelectionForTest(0, 0, 0, 7);
        Assert.Equal("selected", _pane.TermView.GetSelectedText());
        long epoch = buffer.ContentEpoch;

        // The restore runs on the delivery thread. This thread is the UI thread and runs no posted work until it is
        // told to, so the pane's "clear the selection" callback is still queued when the copy below is made: the
        // window in which a copy used to read the selection's old coordinates out of the new rows.
        FloodThenEmitUnseen(s.Id, "the end of the flood\r\n");
        _gate.Set();
        PumpUntil(() => buffer.ContentEpoch != epoch, "the resync was restored", runJobs: false);

        Assert.True(string.IsNullOrEmpty(_pane.TermView.GetSelectedText()));
        Assert.True(_pane.TermView.HasSelection()); // still on screen until the clear runs: Ctrl+C still means copy, not interrupt

        Settle(s.Id);
        Assert.Equal(1, s.ResyncCount);
        Assert.False(_pane.TermView.HasSelection());

        // A selection made on the new rows copies them.
        _pane.TermView.SetSelectionForTest(buffer.Scrollback.Count, 0, buffer.Scrollback.Count, 5);
        Assert.False(string.IsNullOrEmpty(_pane.TermView.GetSelectedText()));
    }

    [AvaloniaFact]
    public void A_reattach_restores_the_title_the_directory_and_the_prompts_mark_the_shell_set_meanwhile()
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => _pane.Session is MuxClientSession { IsAttached: true }, "the hosted pane attached");
        var first = (MuxClientSession)_pane.Session!;
        HeadlessTerminalSession m = _mux.Mux(first.Id);

        Emit(first.Id, "\u001b]2;while attached\u0007\u001b]7;file://localhost/srv/attached\u0007" + PromptStart + "$ " + PromptEnd + "sleep 100" + Accepted + "\r\n");
        Settle(first.Id);
        Assert.Equal("while attached", _pane.CurrentOscTitle);
        string attachedCwd = _pane.CurrentWorkingDirectory!;

        _host.CurrentClient!.Dispose();
        PumpUntil(() => MuxTestText.VisibleText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");

        // The shell goes on in the daemon while no window follows it.
        Emit(first.Id, "\u001b]133;D;0\u0007\u001b]2;while away\u0007\u001b]7;file://localhost/srv/away\u0007" + PromptStart + "$ " + PromptEnd + "back");

        _pane.TermView.Focus();
        _window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Dispatcher.UIThread.RunJobs();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.Equal(first.Id, again.Id);
        PumpUntil(() => again.IsAttached && _pane.CurrentOscTitle == "while away", "the reattach restored the title");
        Settle(again.Id); // the title is posted before the rest is reconciled: wait for the delivery, then run what it queued

        Assert.NotEqual(attachedCwd, m.Cwd);
        Assert.Equal(m.Cwd, _pane.CurrentWorkingDirectory);
        ShellIntegrationMark mark = Assert.NotNull(_pane.Buffer!.CommandStartMark);
        Assert.True(_pane.Buffer.IsAcceptingCommandInput);
        Assert.True(GridQueryReader.TryReadCommandLine(_pane.Buffer, mark, out GridCommandLine line));
        Assert.Equal("back", line.Text);
        Assert.True(_pane.TryGetGridCommandLine(out GridCommandLine assistLine)); // as Command Assist reads it
        Assert.Equal("back", assistLine.Text);
    }

    [AvaloniaFact]
    public void An_explicitly_empty_title_in_skipped_output_is_restored_and_a_title_never_asked_for_is_not_invented()
    {
        MuxClientSession s = StartPane();
        Assert.Null(_pane!.CurrentOscTitle);

        // No title was ever requested: the parser's empty title is the default, and the pane's unset one stays unset.
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty } });
        Dispatcher.UIThread.RunJobs();
        Assert.Null(_pane.CurrentOscTitle);

        // An empty title was requested (and skipped): the pane has it, as it would have from the callback.
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty }, TitleRequested = true });
        PumpUntil(() => _pane.CurrentOscTitle == string.Empty, "the explicitly empty title was restored");

        // A pane with a title that finds a shell which never asked for one has none (unset, not empty).
        _pane.Parser!.Process("\u001b]2;a title\u0007");
        PumpUntil(() => _pane.CurrentOscTitle == "a title", "the pane's own title");
        // (A snapshot that does not say whether a title was requested, with an empty one, is ambiguous: the pane's stays.)
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty }, WorkingDirectory = "/srv/legacy" });
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty } });
        PumpUntil(() => _pane.CurrentWorkingDirectory is { } legacy && legacy.EndsWith("legacy", StringComparison.Ordinal), "the rest of the restore still applied");
        Assert.Equal("a title", _pane.CurrentOscTitle);
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty }, TitleRequested = false });
        PumpUntil(() => _pane.CurrentOscTitle is null, "the unset title was restored as unset");
    }
}
