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
/// output in between. The tab title, which only its parser's callback sets, must end where it would be had the pane
/// parsed every byte, and a plain reattach, which is the same restore, must do the same; and a selection made before the
/// restore must not read or draw the rows that replaced its own.
/// </summary>
/// <remarks>
/// The resyncs here are real: a <see cref="MuxServer"/> with a small send budget, and the pane's delivery thread held
/// in an output handler until the test lets it go, so the daemon parses what the pane is never sent.
/// </remarks>
public sealed class MuxPaneResyncTests : IDisposable
{

    private readonly MuxTestHost _mux = new(
        new MuxServerOptions { ClientSendBudgetBytes = 64 * 1024, ForceConPtyFiltering = false }, pipeCapacityBytes: 16 * 1024);
    private readonly MuxConnectionHost _host;
    private readonly MuxTerminalSessionFactory _factory;
    private readonly ManualResetEventSlim _gate = new(true);
    private TerminalPane? _pane;
    private Avalonia.Controls.Window? _window;
    private MuxConnectionHost? _nativeHost; // a connection that offers the native SIXEL policy, for the test that needs it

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
        _nativeHost?.Dispose();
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

    private MuxClientSession StartPane()
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);

        _pane.SessionFactory = _factory;
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        var session = Assert.IsType<MuxClientSession>(_pane.Session);
        PumpUntil(() => session.IsAttached, "the pane attached");
        Settle(session.Id); // the attach's own snapshot has been delivered: a test that injects one does not race it
        HoldDeliveryAtTheGate(session);
        return session;
    }

    /// <summary>
    /// A pane on a session with the native SIXEL policy: the client has to offer it, and a session gets it only from a
    /// pane with real cell metrics, so the pane is hosted in a window.
    /// </summary>
    private MuxClientSession StartNativeSixelPane()
    {
        _nativeHost = new MuxConnectionHost(ct => MuxClient.ConnectAsync(_mux.Listener.Connect(),
            new MuxClientOptions { MaxSixelRasterPolicy = SixelRasterPolicy.PresenterNativeVersion }, ct), "test", null);
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = new MuxTerminalSessionFactory(_nativeHost, new RecordingSessionFactory(new FakeTerminalSession()), null);
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => _pane.Session is MuxClientSession { IsAttached: true }, "the hosted pane attached");
        var session = (MuxClientSession)_pane.Session!;
        Assert.Equal(SixelRasterPolicy.PresenterNativeVersion, _pane.Buffer!.SixelRasterPolicyVersion);
        Settle(session.Id);
        HoldDeliveryAtTheGate(session);
        return session;
    }

    private static string Sixels(int first, int count) =>
        string.Concat(Enumerable.Range(first, count).Select(i => $"\u001bPq#1;2;100;0;0#1!{i}~\u001b\\\r\n"));

    /// <summary>After the pane's own handler: the delivery thread parses a chunk, then waits here while the gate is closed.</summary>
    private void HoldDeliveryAtTheGate(MuxClientSession session) =>
        session.OutputBytesReceived += _ => _gate.Wait(TimeSpan.FromSeconds(60));

    private void Settle(Guid id)
    {
        MuxClient client = (_nativeHost ?? _host).CurrentClient!; // the host the pane uses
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
    public void A_resync_brings_the_title_to_where_the_daemon_is()
    {
        MuxClientSession s = StartPane();

        // What the pane parses itself: a title.
        Emit(s.Id, "\u001b]2;before the flood\u0007");
        Settle(s.Id);
        Assert.Equal("before the flood", _pane!.CurrentOscTitle);

        // What it never parses: a new title.
        FloodThenEmitUnseen(s.Id, "\u001b]2;after the flood\u0007\r\n");
        ReleaseAndSettle(s);

        PumpUntil(() => _pane.CurrentOscTitle == "after the flood", "the tab title followed the daemon");
        Assert.Equal("after the flood", _pane.GetBaseTabTitle());
        HeadlessTerminalSession m = _mux.Mux(s.Id);
        TerminalStateAssert.AssertEquivalent("[after the resync]", m.Buffer, m.Parser, _pane.Buffer!, _pane.Parser!);

        // And the stream goes on from there as if nothing had been skipped.
        Emit(s.Id, "\u001b]2;and on\u0007");
        Settle(s.Id);
        PumpUntil(() => _pane.CurrentOscTitle == "and on", "the pane's own parser went on from the snapshot");
        Assert.Equal(1, s.ResyncCount);
    }

    [AvaloniaFact]
    public void A_resync_brings_the_working_directory_to_where_the_daemon_is()
    {
        MuxClientSession s = StartPane();
        HeadlessTerminalSession m = _mux.Mux(s.Id);

        // What the pane parses itself: a directory.
        Emit(s.Id, "\u001b]7;file://localhost/srv/before\u0007");
        Settle(s.Id);
        string before = _pane!.CurrentWorkingDirectory!;
        Assert.Equal(m.Cwd, before);

        // What it never parses: a new one.
        FloodThenEmitUnseen(s.Id, "\u001b]7;file://localhost/srv/after\u0007\r\n");
        ReleaseAndSettle(s);

        Assert.NotEqual(before, m.Cwd);
        PumpUntil(() => _pane.CurrentWorkingDirectory == m.Cwd, "the pane's directory followed the daemon");

        // And the stream goes on from there.
        Emit(s.Id, "\u001b]7;file://localhost/srv/and-on\u0007");
        Settle(s.Id);
        PumpUntil(() => _pane.CurrentWorkingDirectory is { } cwd && cwd.EndsWith("and-on", StringComparison.Ordinal), "the pane's own parser went on");
    }

    [AvaloniaFact]
    public void A_restored_directory_is_not_applied_to_a_pane_that_does_not_have_that_session()
    {
        MuxClientSession first = StartPane();
        TerminalPane firstPane = _pane!;
        try
        {
            MuxClientSession other = StartPane(); // another pane's session: what a reconnect leaves an old delivery holding
            firstPane.Parser!.Process("\u001b]7;file://localhost/srv/mine\u0007");
            PumpUntil(() => firstPane.CurrentWorkingDirectory is { } cwd && cwd.EndsWith("mine", StringComparison.Ordinal), "the pane's own directory");
            string mine = firstPane.CurrentWorkingDirectory!;

            firstPane.ApplyRestoredWorkingDirectory(other, new TerminalStateSnapshot { WorkingDirectory = "/srv/not-mine" });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(mine, firstPane.CurrentWorkingDirectory);

            firstPane.ApplyRestoredWorkingDirectory(first, new TerminalStateSnapshot { WorkingDirectory = "/srv/restored" });
            PumpUntil(() => firstPane.CurrentWorkingDirectory == "/srv/restored", "its own session's directory is applied");
        }
        finally
        {
            firstPane.Dispose();
        }
    }

    [AvaloniaFact]
    public void A_resync_tells_Command_Assists_tracker_the_directory_so_the_events_after_it_carry_it()
    {
        MuxClientSession s = StartPane();
        HeadlessTerminalSession m = _mux.Mux(s.Id);
        _pane!.ArmShellIntegrationTracker();
        ShellLifecycleTracker tracker = _pane.ShellLifecycleTrackerForTest!;
        var seen = new List<ShellIntegrationEvent>();
        tracker.EventObserved += seen.Add;

        Emit(s.Id, "\u001b]7;file://localhost/srv/before\u0007");
        Settle(s.Id);
        FloodThenEmitUnseen(s.Id, "\u001b]7;file://localhost/srv/after\u0007\r\n");
        ReleaseAndSettle(s);

        // Seeded on the delivery thread, before anything after the snapshot is parsed: the next prompt's events carry it.
        // The restore raises no directory event of its own (one queued for Command Assist could outlive the session).
        Assert.DoesNotContain(seen, e => e.Type == ShellIntegrationEventType.WorkingDirectoryChanged && e.WorkingDirectory == m.Cwd);
        seen.Clear();
        tracker.HandlePromptReady();
        ShellIntegrationEvent prompt = Assert.Single(seen);
        Assert.Equal(m.Cwd, prompt.WorkingDirectory);
        Assert.EndsWith("after", prompt.WorkingDirectory, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void A_restored_directory_is_not_told_to_the_tracker_of_a_pane_that_does_not_have_that_session()
    {
        MuxClientSession first = StartPane();
        TerminalPane firstPane = _pane!;
        try
        {
            MuxClientSession other = StartPane();
            firstPane.ArmShellIntegrationTracker();
            ShellLifecycleTracker tracker = firstPane.ShellLifecycleTrackerForTest!;
            var seen = new List<ShellIntegrationEvent>();
            tracker.EventObserved += seen.Add;

            firstPane.ApplyRestoredWorkingDirectory(other, new TerminalStateSnapshot { WorkingDirectory = "/srv/not-mine" });
            tracker.HandlePromptReady();
            Assert.Null(Assert.Single(seen).WorkingDirectory);

            seen.Clear();
            firstPane.ApplyRestoredWorkingDirectory(first, new TerminalStateSnapshot { WorkingDirectory = "/srv/restored" });
            Assert.Empty(seen); // seeded: no event of its own
            tracker.HandlePromptReady();
            Assert.Equal("/srv/restored", Assert.Single(seen).WorkingDirectory);
        }
        finally
        {
            firstPane.Dispose();
        }
    }

    [AvaloniaFact]
    public void A_restored_directory_reaches_Command_Assist_after_the_events_queued_before_it()
    {
        MuxClientSession s = StartPane();
        _pane!.ArmShellIntegrationTracker();
        ShellLifecycleTracker tracker = _pane.ShellLifecycleTrackerForTest!;
        var handled = new List<ShellIntegrationEvent>();
        _pane.SetShellEventHandledHookForTest(e => { lock (handled) handled.Add(e); });

        // Command Assist's queue is held (a history write), and an event the stream raised before the snapshot waits in it.
        var hold = new TaskCompletionSource();
        Task barrier = _pane.EnqueueShellEventBarrierForTest(() => hold.Task);
        tracker.HandleWorkingDirectoryChanged("/srv/before");
        _pane.ApplyRestoredWorkingDirectory(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/restored" });
        hold.SetResult();
        barrier.GetAwaiter().GetResult();

        // The restored directory is handed on after it, so it is the one Command Assist is left with.
        PumpUntil(() => { lock (handled) return handled.Count >= 2; }, "both events were handed on");
        lock (handled)
        {
            Assert.Equal(["/srv/before", "/srv/restored"], handled.Select(e => e.WorkingDirectory));
            Assert.Equal(ShellIntegrationEventType.WorkingDirectoryChanged, handled[1].Type);
        }
    }

    [AvaloniaFact]
    public void A_restored_directory_still_queued_when_the_pane_moves_to_another_session_is_not_handed_on()
    {
        MuxClientSession s = StartPane();
        _pane!.ArmShellIntegrationTracker();
        var handled = new List<ShellIntegrationEvent>();
        _pane.SetShellEventHandledHookForTest(e => { lock (handled) handled.Add(e); });

        var hold = new TaskCompletionSource();
        Task barrier = _pane.EnqueueShellEventBarrierForTest(() => hold.Task);
        _pane.ApplyRestoredWorkingDirectory(s, new TerminalStateSnapshot { WorkingDirectory = "/srv/restored" });

        // A reconnect overtakes it while it waits.
        _pane.SetSessionForTest(new FakeTerminalSession());
        bool drained = false;
        Task after = _pane.EnqueueShellEventBarrierForTest(() => { drained = true; return Task.CompletedTask; });
        hold.SetResult();
        barrier.GetAwaiter().GetResult();
        after.GetAwaiter().GetResult();

        Assert.True(drained);
        lock (handled) Assert.Empty(handled);
        _pane.SetSessionForTest(s);
    }

    [AvaloniaFact]
    public void A_restored_directory_is_bounded_and_one_the_pane_shows_is_not_announced_again()
    {
        MuxClientSession s = StartPane();
        var announced = new List<string>();
        _pane!.WorkingDirectoryChanged += (_, cwd) => announced.Add(cwd);

        // Longer than a daemon carries: what a peer sent is not taken.
        _pane.ApplyRestoredWorkingDirectory(s, new TerminalStateSnapshot { WorkingDirectory = "/" + new string('d', HeadlessTerminalSession.MaxSnapshotDirectoryChars) });
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(announced);

        string atLimit = "/" + new string('d', HeadlessTerminalSession.MaxSnapshotDirectoryChars - 1);
        _pane.ApplyRestoredWorkingDirectory(s, new TerminalStateSnapshot { WorkingDirectory = atLimit });
        PumpUntil(() => _pane.CurrentWorkingDirectory == atLimit, "a directory at the limit is applied");

        // The same again (a resync where the directory did not change): no second announcement.
        _pane.ApplyRestoredWorkingDirectory(s, new TerminalStateSnapshot { WorkingDirectory = atLimit });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([atLimit], announced);

        // None in the snapshot (never reported, or shed to fit): the pane keeps its own.
        _pane.ApplyRestoredWorkingDirectory(s, new TerminalStateSnapshot());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(atLimit, _pane.CurrentWorkingDirectory);
    }

    [AvaloniaFact]
    public void A_pane_showing_more_than_half_the_image_budget_restores_a_resync_of_the_same_images()
    {
        // The pane's own image owners stay charged to the 256-placement budget until a later frame disposes them, so a
        // restore that reserved a second owner for each of 129 images was refused, and the pane let go of its session.
        MuxClientSession s = StartNativeSixelPane();
        HeadlessTerminalSession m = _mux.Mux(s.Id);
        const int count = 129;
        Emit(s.Id, Sixels(1, count));
        Settle(s.Id);
        TerminalBuffer buffer = _pane!.Buffer!;
        Assert.Equal(count, buffer.Images.Count);
        object[] owners = buffer.Images.Select(image => image.ImageHandle).ToArray();
        Assert.All(owners, owner => Assert.IsNotType<SixelSource>(owner));

        TerminalStateSnapshot snapshot = OffThread(() => m.InvokeAsync(() => m.CaptureSnapshot(1000)));
        Assert.Equal(count, snapshot.Sixels!.Count);
        long epoch = buffer.ContentEpoch;
        _pane.HandleMuxSnapshot(s, snapshot); // what a resync delivers
        Dispatcher.UIThread.RunJobs();

        Assert.True(buffer.ContentEpoch > epoch, "the snapshot was restored, not skipped: same owners alone would not show it");
        Assert.True(s.IsAttached);
        Assert.DoesNotContain(TerminalPane.MuxDisconnectedBanner, MuxTestText.VisibleText(buffer));
        Assert.Equal(owners, buffer.Images.Select(image => image.ImageHandle).ToArray()); // each image kept its decoded owner

        // And the stream goes on into the restored buffer.
        Emit(s.Id, "after the resync\r\n");
        Settle(s.Id);
        Assert.Contains("after the resync", MuxTestText.VisibleText(buffer));
    }

    [AvaloniaFact]
    public void A_reattach_restores_the_title_the_shell_set_meanwhile()
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => _pane.Session is MuxClientSession { IsAttached: true }, "the hosted pane attached");
        var first = (MuxClientSession)_pane.Session!;

        Emit(first.Id, "\u001b]2;while attached\u0007");
        Settle(first.Id);
        Assert.Equal("while attached", _pane.CurrentOscTitle);

        _host.CurrentClient!.Dispose();
        PumpUntil(() => MuxTestText.VisibleText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");

        // The shell goes on in the daemon while no window follows it.
        Emit(first.Id, "\u001b]2;while away\u0007\u001b]7;file://localhost/srv/while-away\u0007");

        _pane.TermView.Focus();
        _window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Dispatcher.UIThread.RunJobs();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.Equal(first.Id, again.Id);
        PumpUntil(() => again.IsAttached && _pane.CurrentOscTitle == "while away", "the reattach restored the title");
        PumpUntil(() => _pane.CurrentWorkingDirectory == _mux.Mux(first.Id).Cwd, "the reattach restored the directory");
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
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty } });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("a title", _pane.CurrentOscTitle);
        _pane.ApplyRestoredTitle(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty }, TitleRequested = false });
        PumpUntil(() => _pane.CurrentOscTitle is null, "the unset title was restored as unset");
    }
}
