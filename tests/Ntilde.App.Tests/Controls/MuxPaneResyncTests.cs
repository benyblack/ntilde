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
using Ntilde.Controls;
using Ntilde.Mux;
using Ntilde.Mux.Contracts;
using Ntilde.Mux.Tests.Support;
using Ntilde.Shell.Mux;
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
        Assert.Equal(1, session.ResyncCount);
    }

    [AvaloniaFact]
    public void A_resync_brings_the_title_the_directory_and_a_finished_command_to_where_the_daemon_is()
    {
        MuxClientSession s = StartPane();
        HeadlessTerminalSession m = _mux.Mux(s.Id);
        var finished = new List<int?>();
        int started = 0;
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.CommandStarted += _ => started++;

        // What the pane parses itself: a prompt, and a command accepted at it.
        Emit(s.Id, "\u001b]2;before the flood\u0007\u001b]7;file://localhost/srv/before\u0007" + PromptStart + "$ " + PromptEnd + "cat big" + Accepted + "\r\n");
        Settle(s.Id);
        Assert.Equal("before the flood", _pane.CurrentOscTitle);
        string before = _pane.CurrentWorkingDirectory!;
        Assert.Equal(m.Cwd, before);
        Assert.Equal(TerminalShellIntegrationState.PhaseRunning, _pane.ShellPhaseForTest);
        Assert.Equal(1, started);
        Assert.NotNull(_pane.Buffer!.CommandOutputStartMark); // the pane took the output region at C

        // What it never parses: the command's end, a new title, a new directory, and the next prompt.
        FloodThenEmitUnseen(s.Id,
            "\u001b]133;D;3\u0007\u001b]2;after the flood\u0007\u001b]7;file://localhost/srv/after\u0007" + PromptStart + "$ " + PromptEnd + "next");
        ReleaseAndSettle(s);

        PumpUntil(() => _pane.CurrentOscTitle == "after the flood", "the tab title followed the daemon");
        Assert.Equal("after the flood", _pane.GetBaseTabTitle());
        Assert.NotEqual(before, m.Cwd);
        Assert.Equal(m.Cwd, _pane.CurrentWorkingDirectory);

        // The command the pane saw start is over, with the exit code its D carried, and nothing started since.
        Assert.Equal([3], finished);
        Assert.Equal(3, _pane.LastExitCode);
        Assert.Equal(1, started);
        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);

        // The prompt the pane now shows has its mark, in the pane's own row numbering: the command line reads back.
        TerminalBuffer buffer = _pane.Buffer!;
        ShellIntegrationMark mark = Assert.NotNull(buffer.CommandStartMark);
        Assert.Equal(buffer.Scrollback.Generation, mark.Generation);
        Assert.True(buffer.IsAcceptingCommandInput);
        Assert.Null(buffer.CommandOutputStartMark);
        Assert.True(GridQueryReader.TryReadCommandLine(buffer, mark, out GridCommandLine line));
        Assert.Equal("next", line.Text);
        TerminalStateAssert.AssertEquivalent("[after the resync]", m.Buffer, m.Parser, buffer, _pane.Parser!);

        // And the stream goes on from there as if nothing had been skipped: the next command is this pane's own again.
        Emit(s.Id, Accepted + "\r\nout\r\n\u001b]133;D;0\u0007");
        Settle(s.Id);
        Assert.Equal([3, 0], finished);
        Assert.Equal(2, started);
        Assert.Equal(0, _pane.LastExitCode);
        Assert.Equal(1, s.ResyncCount);
    }

    [AvaloniaFact]
    public void A_resync_that_skips_whole_commands_reports_the_last_one_and_the_one_still_running()
    {
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        int started = 0;
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.CommandStarted += _ => started++;

        // What the lifecycle tracker hears is what reaches command history (an exit code and a duration on the
        // pending entry), so it is recorded too.
        _pane.ArmShellIntegrationTracker();
        var tracked = new List<ShellIntegrationEvent>();
        _pane.ShellLifecycleTrackerForTest!.EventObserved += shellEvent =>
        {
            if (shellEvent.Type is ShellIntegrationEventType.CommandAccepted or ShellIntegrationEventType.CommandFinished) tracked.Add(shellEvent);
        };

        Emit(s.Id, PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);

        // Two commands the pane never sees accepted: one that ends, and one that is still running at the snapshot.
        FloodThenEmitUnseen(s.Id,
            "first" + Accepted + "\r\nout\r\n\u001b]133;D;5\u0007" + PromptStart + "$ " + PromptEnd + "second" + Accepted + "\r\nrunning\r\n");
        ReleaseAndSettle(s);

        Assert.Equal(TerminalShellIntegrationState.PhaseRunning, _pane.ShellPhaseForTest);
        Assert.Equal(2, started);              // the one that ended, and the one that runs
        Assert.Equal([5], finished);           // the first ended with the code its own D carried
        Assert.Null(_pane.LastExitCode);       // a command is running
        Assert.Null(_pane.LastRelevantCommandTextForTest); // no text is known for it, so none is claimed
        Assert.False(_pane.Buffer!.IsAcceptingCommandInput);
        Assert.NotNull(_pane.Buffer.CommandOutputStartMark); // where the daemon took the running command's output to begin

        // The tracker hears both submissions (a submission is what clears the Command Assist surface), and the end of the
        // one that ended with no result: it closes the pending history entry (a command submitted here whose C was
        // skipped) without giving it an exit code of a command whose text is not known, or a duration measured between
        // two marks raised in the same instant.
        Assert.Equal(
            [ShellIntegrationEventType.CommandAccepted, ShellIntegrationEventType.CommandFinished, ShellIntegrationEventType.CommandAccepted],
            tracked.Select(shellEvent => shellEvent.Type));
        Assert.Equal((null, null), (tracked[1].ExitCode, tracked[1].Duration));

        // Its end is parsed by the pane itself, as any command's is.
        Emit(s.Id, "\u001b]133;D;7\u0007");
        Settle(s.Id);
        Assert.Equal([5, 7], finished);
        Assert.Equal(7, _pane.LastExitCode);
        // Its exit code is the pane's (above), but not command history's: the pane never saw this command accepted. Its end
        // is passed on with no result, which closes the entry of a command submitted here without letting a later one patch it.
        Assert.DoesNotContain(tracked, shellEvent => shellEvent.ExitCode == 7);
        Assert.Equal(4, tracked.Count);
        Assert.Equal((ShellIntegrationEventType.CommandFinished, (int?)null, (TimeSpan?)null), (tracked[3].Type, tracked[3].ExitCode, tracked[3].Duration));
        Assert.Null(_pane.Buffer.CommandStartMark);
    }

    [AvaloniaFact]
    public void A_later_completion_with_no_start_does_not_become_the_result_of_the_command_before_it()
    {
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.ArmShellIntegrationTracker();
        var tracked = new List<ShellIntegrationEvent>();
        _pane.ShellLifecycleTrackerForTest!.EventObserved += shellEvent =>
        {
            if (shellEvent.Type == ShellIntegrationEventType.CommandFinished) tracked.Add(shellEvent);
        };
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "make" + Accepted + "\r\n");
        Settle(s.Id);

        // Skipped: the command's own D (exit 7, 100 ms), then the D a prompt hook sends with no command before it.
        FloodThenEmitUnseen(s.Id, "\u001b]133;D;7;100\u0007" + PromptStart + "$ " + PromptEnd + "\r\n\u001b]133;D;0\u0007" + PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);

        // The pane hears both, in order, and holds the latest; command history hears the command's own result, and the D
        // with no command before it only as an end with no result (it never replaces that result).
        Assert.Equal([7, 0], finished);
        Assert.Equal(0, _pane.LastExitCode);
        Assert.Equal(2, tracked.Count);
        Assert.Equal((7, TimeSpan.FromMilliseconds(100)), (tracked[0].ExitCode, tracked[0].Duration));
        Assert.Equal((null, null), (tracked[1].ExitCode, tracked[1].Duration));
    }

    [AvaloniaFact]
    public void A_prompt_with_no_completion_before_it_does_not_finish_the_command_the_pane_saw_start()
    {
        // A shell may print its next prompt without a D. A D raised for it would close the pending history entry
        // that the real D is meant to complete.
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.SetAgentOutputPanelOpen(true);
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "job" + Accepted + "\r\nOUTPUT\r\n");
        Settle(s.Id);
        PumpUntil(() => _pane.AgentOutputForTest!.IsStreaming, "the panel streams the command's output");

        FloodThenEmitUnseen(s.Id, PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);
        Assert.Empty(finished);
        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);

        // Its real D, parsed later, is the one completion.
        Emit(s.Id, "\u001b]133;D;3\u0007");
        Settle(s.Id);
        Assert.Equal([3], finished);
    }

    [AvaloniaFact]
    public void A_skipped_completion_ends_the_panels_streaming_state()
    {
        MuxClientSession s = StartPane();
        _pane!.SetAgentOutputPanelOpen(true);
        var panel = _pane.AgentOutputForTest!;
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "job" + Accepted + "\r\nOUTPUT\r\n");
        Settle(s.Id);
        PumpUntil(() => panel.IsStreaming, "the panel streams the command's output");

        FloodThenEmitUnseen(s.Id, "\u001b]133;D;0\u0007" + PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);

        Assert.False(panel.IsStreaming);
    }

    [AvaloniaFact]
    public void A_completion_with_no_command_start_before_it_still_reaches_the_pane()
    {
        // A shell may report a D at every prompt, with no C before it. No command count shows such a one.
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        int started = 0;
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.CommandStarted += _ => started++;
        Emit(s.Id, PromptStart + "$ " + PromptEnd);
        Settle(s.Id);

        FloodThenEmitUnseen(s.Id, "\r\n\u001b]133;D;1\u0007" + PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);

        Assert.Equal([1], finished);
        Assert.Equal(1, _pane.LastExitCode);
        Assert.Equal(0, started);
        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);

        // And one the pane parses itself is not raised twice by a later resync.
        Emit(s.Id, "\r\n\u001b]133;D;2\u0007" + PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        Assert.Equal([1, 2], finished);
    }

    [AvaloniaFact]
    public void A_command_the_pane_saw_start_is_finished_with_the_result_of_its_own_mark_even_when_a_later_one_started_in_the_gap()
    {
        MuxClientSession s = StartPane();
        _pane!.ArmShellIntegrationTracker();
        var finishes = new List<ShellIntegrationEvent>();
        _pane.ShellLifecycleTrackerForTest!.EventObserved += shellEvent =>
        {
            if (shellEvent.Type == ShellIntegrationEventType.CommandFinished) finishes.Add(shellEvent);
        };

        // The pane sees a command start. Its end, with no duration reported, is skipped: the daemon measured it.
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "one" + Accepted + "\r\n");
        Settle(s.Id);
        FloodThenEmitUnseen(s.Id, "\u001b]133;D;4\u0007" + PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);
        ShellIntegrationEvent own = Assert.Single(finishes);
        Assert.Equal(4, own.ExitCode);
        Assert.NotNull(own.Duration); // the daemon's, from that command's own C to its D

        // It sees another start. This time a later command starts in the gap, so the end it saw start is replayed with the
        // code and duration of its own mark, and the later command is the one running.
        Emit(s.Id, "two" + Accepted + "\r\n");
        Settle(s.Id);
        Assert.Equal(1, s.ResyncCount);
        _gate.Reset();
        for (int i = 0; i < 4000; i++) _mux.Fake(s.Id).Emit($"{i:D6} a line of output that a window parsing more slowly than its daemon falls behind on, a second time\r\n");
        Emit(s.Id, "\u001b]133;D;5\u0007" + PromptStart + "$ " + PromptEnd + "three" + Accepted + "\r\n");
        _gate.Set();
        Settle(s.Id);
        Assert.Equal(2, s.ResyncCount);

        Assert.Equal(2, finishes.Count);
        Assert.Equal(5, finishes[1].ExitCode);
        Assert.NotNull(finishes[1].Duration);  // the daemon's, from that command's own C to its D: never one measured to the resync
        Assert.Equal(TerminalShellIntegrationState.PhaseRunning, _pane.ShellPhaseForTest);
    }

    [AvaloniaFact]
    public void A_resync_at_an_unchanged_prompt_keeps_the_prompt_usable_and_raises_no_command()
    {
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        int started = 0;
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.CommandStarted += _ => started++;

        Emit(s.Id, PromptStart + "$ " + PromptEnd + "typed");
        Settle(s.Id);
        ShellIntegrationMark before = Assert.NotNull(_pane.Buffer!.CommandStartMark);

        // Output with no marks at all (a background job writing over the prompt), then the line redrawn.
        FloodThenEmitUnseen(s.Id, "\r\u001b[K" + PromptStart + "$ " + PromptEnd + "typed more");
        ReleaseAndSettle(s);

        Assert.Empty(finished);
        Assert.Equal(0, started);
        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);
        ShellIntegrationMark mark = Assert.NotNull(_pane.Buffer.CommandStartMark);
        Assert.NotEqual(before, mark); // every row was replaced: the old coordinates are not the prompt's any more
        Assert.True(_pane.Buffer.IsAcceptingCommandInput);
        Assert.True(GridQueryReader.TryReadCommandLine(_pane.Buffer, mark, out GridCommandLine line));
        Assert.Equal("typed more", line.Text);
    }

    [AvaloniaFact]
    public void A_command_the_pane_saw_start_still_gets_its_end_when_a_resync_at_the_next_prompt_came_first()
    {
        // The shell prints its next prompt before the D (one resync skips that prompt), and the D is skipped by a
        // second resync. The command is still the one the pane saw start: its history entry is completed, with its own
        // result, and not treated as an unrelated completion.
        MuxClientSession s = StartPane();
        _pane!.ArmShellIntegrationTracker();
        var finishes = new List<ShellIntegrationEvent>();
        _pane.ShellLifecycleTrackerForTest!.EventObserved += shellEvent =>
        {
            if (shellEvent.Type == ShellIntegrationEventType.CommandFinished) finishes.Add(shellEvent);
        };
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "job" + Accepted + "\r\n");
        Settle(s.Id);

        FloodThenEmitUnseen(s.Id, PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);
        Assert.Empty(finishes);

        Emit(s.Id, "x");
        Settle(s.Id);
        _gate.Reset();
        for (int i = 0; i < 4000; i++) _mux.Fake(s.Id).Emit($"{i:D6} a line of output that a window parsing more slowly than its daemon falls behind on, a second time\r\n");
        Emit(s.Id, "\u001b]133;D;6;250\u0007" + PromptStart + "$ " + PromptEnd);
        _gate.Set();
        Settle(s.Id);
        Assert.Equal(2, s.ResyncCount);

        ShellIntegrationEvent own = Assert.Single(finishes);
        Assert.Equal((6, TimeSpan.FromMilliseconds(250)), (own.ExitCode, own.Duration));
        Assert.Equal(6, _pane.LastExitCode);
    }

    [AvaloniaFact]
    public void A_shell_that_sends_B_and_never_A_does_not_get_a_prompt_ready_the_stream_never_carried()
    {
        MuxClientSession s = StartPane();
        var events = new List<ShellIntegrationEventType>();
        _pane!.ArmShellIntegrationTracker();
        _pane.ShellLifecycleTrackerForTest!.EventObserved += shellEvent => events.Add(shellEvent.Type);

        FloodThenEmitUnseen(s.Id, "$ " + PromptEnd + "typing");
        ReleaseAndSettle(s);

        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);
        Assert.DoesNotContain(ShellIntegrationEventType.PromptReady, events);
        Assert.NotNull(_pane.Buffer!.CommandStartMark);
    }

    [AvaloniaFact]
    public void A_skipped_bare_D_is_replayed_with_no_exit_code_and_leaves_the_last_one_alone()
    {
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "x" + Accepted + "\u001b]133;D;4\u0007" + PromptStart + "$ " + PromptEnd);
        Settle(s.Id);
        Assert.Equal([4], finished);

        FloodThenEmitUnseen(s.Id, "\u001b]133;D\u0007" + PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);

        Assert.Equal([4, null], finished);
        Assert.Equal(4, _pane.LastExitCode);
    }

    [AvaloniaFact]
    public void A_reconnect_during_a_running_command_goes_on_reading_its_output_region()
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => _pane.Session is MuxClientSession { IsAttached: true }, "the hosted pane attached");
        var first = (MuxClientSession)_pane.Session!;
        _pane.SetAgentOutputPanelOpen(true);
        var panel = _pane.AgentOutputForTest!;
        Emit(first.Id, PromptStart + "$ " + PromptEnd + "job" + Accepted + "\r\nFIRST-LINE\r\n");
        Settle(first.Id);
        PumpUntil(() => panel.IsStreaming, "the panel streams the command's output");

        _host.CurrentClient!.Dispose();
        PumpUntil(() => MuxTestText.VisibleText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");
        Emit(first.Id, "SECOND-LINE\r\n");

        _pane.TermView.Focus();
        _window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Dispatcher.UIThread.RunJobs();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        PumpUntil(() => again.IsAttached, "the reattach finished");
        Settle(again.Id);

        // The command is the same one and still runs: the region is read again, with what it printed meanwhile.
        PumpUntil(() => panel.MarkdownText.Contains("SECOND-LINE", StringComparison.Ordinal), "the panel read the region again");
        Assert.True(panel.IsStreaming);
    }

    [AvaloniaFact]
    public void A_reconnect_at_an_unchanged_prompt_keeps_the_last_exit_code()
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => _pane.Session is MuxClientSession { IsAttached: true }, "the hosted pane attached");
        var first = (MuxClientSession)_pane.Session!;
        Emit(first.Id, PromptStart + "$ " + PromptEnd + "false" + Accepted + "\r\n\u001b]133;D;1\u0007" + PromptStart + "$ " + PromptEnd);
        Settle(first.Id);
        Assert.Equal(1, _pane.LastExitCode);

        _host.CurrentClient!.Dispose();
        PumpUntil(() => MuxTestText.VisibleText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");
        var finished = new List<int?>();
        _pane.CommandFinished += (_, code) => finished.Add(code);

        _pane.TermView.Focus();
        _window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Dispatcher.UIThread.RunJobs();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        PumpUntil(() => again.IsAttached, "the reattach finished");
        Settle(again.Id);

        Assert.Equal(1, _pane.LastExitCode); // the reconnect cleared it; the snapshot carries it
        Assert.Empty(finished);              // and nothing finished again
    }

    [AvaloniaFact]
    public void A_replayed_failure_reads_no_output_of_the_later_command_the_snapshot_holds()
    {
        MuxClientSession s = StartPane();
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "make" + Accepted + "\r\nFIRST-OUTPUT\r\n");
        Settle(s.Id);

        // Skipped: the first command's failing end, and a second command that is running at the snapshot. The output
        // region the restored buffer marks is the second command's, and nothing of the first is left to read.
        FloodThenEmitUnseen(s.Id,
            "\u001b]133;D;2\u0007" + PromptStart + "$ " + PromptEnd + "second" + Accepted + "\r\nSECOND-PARTIAL\r\n");
        ReleaseAndSettle(s);

        Assert.Null(_pane!.LastExitCode); // the second command runs
        Assert.Null(_pane.LastFailureOutputTailForTest);
    }

    [AvaloniaFact]
    public void A_completion_whose_duration_does_not_fit_a_time_span_does_not_stop_the_marks_after_it()
    {
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.ArmShellIntegrationTracker();
        var finishes = new List<ShellIntegrationEvent>();
        _pane.ShellLifecycleTrackerForTest!.EventObserved += shellEvent =>
        {
            if (shellEvent.Type == ShellIntegrationEventType.CommandFinished) finishes.Add(shellEvent);
        };
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "x" + Accepted + "\r\n");
        Settle(s.Id);

        FloodThenEmitUnseen(s.Id, "\u001b]133;D;1;9000000000000000\u0007" + PromptStart + "$ " + PromptEnd);
        ReleaseAndSettle(s);

        Assert.Equal([1], finished);
        Assert.Equal((1, null), (Assert.Single(finishes).ExitCode, Assert.Single(finishes).Duration)); // history hears it, with no duration
        Assert.Equal(1, _pane.LastExitCode);
        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);
        Assert.NotNull(_pane.Buffer!.CommandStartMark);
    }

    [AvaloniaFact]
    public void A_failed_attach_that_followed_nothing_does_not_make_the_next_one_forget_what_the_pane_had_seen()
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => _pane.Session is MuxClientSession { IsAttached: true }, "the hosted pane attached");
        var first = (MuxClientSession)_pane.Session!;
        Emit(first.Id, PromptStart + "$ " + PromptEnd + "false" + Accepted + "\r\n\u001b]133;D;1\u0007" + PromptStart + "$ " + PromptEnd);
        Settle(first.Id);

        _host.CurrentClient!.Dispose();
        PumpUntil(() => MuxTestText.VisibleText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");
        var finished = new List<int?>();
        _pane.CommandFinished += (_, code) => finished.Add(code);

        // An attempt that is reset for and fails before its snapshot comes (as the attach failure does): the next one
        // goes on from what the pane followed before it.
        _pane.ResetStreamStateForTest();
        _pane.ResetStreamStateForTest();

        _pane.TermView.Focus();
        _window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Dispatcher.UIThread.RunJobs();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        PumpUntil(() => again.IsAttached, "the reattach finished");
        Settle(again.Id);

        Assert.Empty(finished); // marks the pane had parsed are not raised again
        Assert.Equal(1, _pane.LastExitCode);
    }

    [AvaloniaFact]
    public void A_fresh_shell_under_the_same_session_id_is_not_taken_for_the_one_the_pane_followed()
    {
        // A daemon that restarts starts a fresh shell under the saved session id. The pane's count of the old shell's marks
        // says nothing about the new one's, which is told apart by the stream the daemon names.
        MuxClientSession s = StartPane();
        int commandsStarted = 0;
        _pane!.CommandStarted += _ => commandsStarted++;
        static TerminalStateSnapshot Snapshot(Guid stream) => new()
        {
            Shell = new TerminalShellIntegrationState
            {
                Stream = stream,
                Sequence = 3,
                Marks =
                [
                    new TerminalShellLifecycleMark { Sequence = 1, Kind = TerminalShellIntegrationState.PhasePrompt },
                    new TerminalShellLifecycleMark { Sequence = 2, Kind = TerminalShellIntegrationState.PhaseInput },
                    new TerminalShellLifecycleMark { Sequence = 3, Kind = TerminalShellIntegrationState.PhaseRunning },
                ],
            },
        };
        Guid oldShell = Guid.NewGuid(), newShell = Guid.NewGuid();

        _pane.ReconcileStreamStateForTest(s, Snapshot(oldShell));
        PumpUntil(() => commandsStarted == 1, "the pane heard the command start");

        // The pane lets go of the session and reattaches (the reset is what a new attempt starts with): the same shell.
        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, Snapshot(oldShell));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, commandsStarted);

        // The same session id with another shell behind it: its third mark is a new command.
        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, Snapshot(newShell));
        PumpUntil(() => commandsStarted == 2, "the new shell's command start was raised");
    }

    [AvaloniaFact]
    public void A_pane_attached_before_the_first_mark_still_tells_a_replacement_shell_from_its_own()
    {
        MuxClientSession s = StartPane();
        int commandsStarted = 0;
        _pane!.CommandStarted += _ => commandsStarted++;
        Guid oldShell = Guid.NewGuid(), newShell = Guid.NewGuid();

        // The attach's snapshot names the stream and carries no mark yet; the shell then sends three, which the pane parses.
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { Shell = new TerminalShellIntegrationState { Stream = oldShell } });
        _pane.Parser!.Process(PromptStart + "$ " + PromptEnd + "x" + Accepted + "\r\n");
        PumpUntil(() => commandsStarted == 1, "the pane heard the command start");

        // A fresh shell under the same id, whose third mark is a command start: the pane's count says nothing of it.
        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot
        {
            Shell = new TerminalShellIntegrationState
            {
                Stream = newShell,
                Sequence = 3,
                Marks =
                [
                    new TerminalShellLifecycleMark { Sequence = 1, Kind = TerminalShellIntegrationState.PhasePrompt },
                    new TerminalShellLifecycleMark { Sequence = 2, Kind = TerminalShellIntegrationState.PhaseInput },
                    new TerminalShellLifecycleMark { Sequence = 3, Kind = TerminalShellIntegrationState.PhaseRunning },
                ],
            },
        });
        PumpUntil(() => commandsStarted == 2, "the replacement shell's command start was raised");
    }

    [AvaloniaFact]
    public void A_restore_still_in_progress_when_the_pane_lets_go_of_its_session_does_not_write_the_next_streams_state()
    {
        MuxClientSession s = StartPane();
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _pane!.Parser!.OnWorkingDirectoryChanged += _ => { inside.Set(); release.Wait(TimeSpan.FromSeconds(30)); };
        var snapshot = new TerminalStateSnapshot
        {
            WorkingDirectory = "/srv/elsewhere",
            Shell = new TerminalShellIntegrationState
            {
                Stream = Guid.NewGuid(),
                Sequence = 3,
                Marks =
                [
                    new TerminalShellLifecycleMark { Sequence = 1, Kind = TerminalShellIntegrationState.PhasePrompt },
                    new TerminalShellLifecycleMark { Sequence = 2, Kind = TerminalShellIntegrationState.PhaseInput },
                    new TerminalShellLifecycleMark { Sequence = 3, Kind = TerminalShellIntegrationState.PhaseRunning },
                ],
            },
        };

        // The delivery thread is inside the reconciliation (held in the directory callback) when the pane resets for a
        // new session: the reset waits for it, and what the reconciliation wrote belongs to the stream being let go of.
        Task delivery = Task.Run(() => _pane.ReconcileStreamStateForTest(s, snapshot));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(30)), "the reconciliation started");
        Task reset = Task.Run(() => _pane.ResetStreamStateForTest());
        // Short on purpose: nothing is awaited here, the test asserts the reset does not finish while the gate is held.
        Assert.False(reset.Wait(TimeSpan.FromMilliseconds(300)), "the reset waited for the reconciliation");

        release.Set();
        Assert.True(Task.WhenAll(delivery, reset).Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(0, _pane.ShellSeqForTest); // the next stream starts with nothing seen
    }

    [AvaloniaFact]
    public void A_count_the_pane_cannot_tie_to_a_stream_is_not_carried_over_a_reconnect()
    {
        // The pane parsed three marks but never learned which shell sent them (a daemon that names no stream): it cannot
        // say that a snapshot's third mark is one it has seen.
        MuxClientSession s = StartPane();
        _pane!.ResetStreamStateForTest(); // what the attach told it of its stream is gone
        int commandsStarted = 0;
        _pane.CommandStarted += _ => commandsStarted++;
        _pane.Parser!.Process(PromptStart + "$ " + PromptEnd + "x" + Accepted + "\r\n");
        PumpUntil(() => commandsStarted == 1, "the pane heard the command start");

        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot
        {
            Shell = new TerminalShellIntegrationState
            {
                Stream = Guid.NewGuid(),
                Sequence = 3,
                Marks =
                [
                    new TerminalShellLifecycleMark { Sequence = 1, Kind = TerminalShellIntegrationState.PhasePrompt },
                    new TerminalShellLifecycleMark { Sequence = 2, Kind = TerminalShellIntegrationState.PhaseInput },
                    new TerminalShellLifecycleMark { Sequence = 3, Kind = TerminalShellIntegrationState.PhaseRunning },
                ],
            },
        });
        PumpUntil(() => commandsStarted == 2, "the command start was raised again");
    }

    [AvaloniaFact]
    public void The_exit_code_of_a_restore_queued_for_the_UI_is_not_applied_after_the_pane_let_go_of_that_session()
    {
        MuxClientSession s = StartPane();
        _pane!.ReconcileStreamStateForTest(s, new TerminalStateSnapshot
        {
            Shell = new TerminalShellIntegrationState
            {
                Stream = Guid.NewGuid(),
                Sequence = 1,
                Marks = [new TerminalShellLifecycleMark { Sequence = 1, Kind = TerminalShellIntegrationState.PhasePrompt }],
                ExitCode = 5,
            },
        });

        // The reconnect that clears the code comes before the UI thread gets to the queued update.
        _pane.Dispose();
        Dispatcher.UIThread.RunJobs();
        Assert.Null(_pane.LastExitCode);
    }

    [AvaloniaFact]
    public void A_resync_during_a_command_the_tracker_already_follows_keeps_its_pending_read()
    {
        MuxClientSession s = StartPane();
        _pane!.SetAgentOutputPanelOpen(true);
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "job" + Accepted + "\r\nOUTPUT\r\n");
        Settle(s.Id);
        var tracker = _pane.AgentOutputTrackerForTest!;
        int generation = tracker.GenerationForTest;

        // A snapshot whose newest mark is that same C (seen): the tracker is not told of a new command.
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot
        {
            Shell = new TerminalShellIntegrationState
            {
                Sequence = 3,
                Marks =
                [
                    new TerminalShellLifecycleMark { Sequence = 1, Kind = TerminalShellIntegrationState.PhasePrompt },
                    new TerminalShellLifecycleMark { Sequence = 2, Kind = TerminalShellIntegrationState.PhaseInput },
                    new TerminalShellLifecycleMark { Sequence = 3, Kind = TerminalShellIntegrationState.PhaseRunning },
                ],
            },
        });
        Assert.Equal(generation, tracker.GenerationForTest);
    }

    private static TerminalStateSnapshot ReplaySnapshot(Guid stream, string? directory = null, int? exitCode = null) => new()
    {
        WorkingDirectory = directory,
        Shell = new TerminalShellIntegrationState
        {
            Stream = stream,
            Sequence = 2,
            Marks =
            [
                new TerminalShellLifecycleMark { Sequence = 1, Kind = TerminalShellIntegrationState.PhaseRunning },
                new TerminalShellLifecycleMark { Sequence = 2, Kind = TerminalShellIntegrationState.PhaseFinished, ExitCode = 7 },
            ],
            ExitCode = exitCode,
        },
    };

    [AvaloniaFact]
    public void The_events_a_replay_queued_for_the_UI_are_dropped_once_the_pane_follows_another_shell()
    {
        MuxClientSession s = StartPane();
        var finished = new List<int?>();
        int started = 0;
        _pane!.CommandFinished += (_, code) => finished.Add(code);
        _pane.CommandStarted += _ => started++;
        string? directoryBefore = _pane.CurrentWorkingDirectory;
        Guid oldShell = Guid.NewGuid(), newShell = Guid.NewGuid();
        _pane.ResetStreamStateForTest(); // a first attach: the pane does not know its stream's id yet

        // A snapshot whose marks replay a command's start and end, queued for the UI thread, which has not run them.
        _pane.ReconcileStreamStateForTest(s, ReplaySnapshot(oldShell, "/srv/the-old-shell", exitCode: 7));

        // The reconnect finds another shell behind the session id: its exit code, directory and events these are not.
        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { Shell = new TerminalShellIntegrationState { Stream = newShell } });
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(directoryBefore, _pane.CurrentWorkingDirectory);
        Assert.Empty(finished);
        Assert.Equal(0, started);
        Assert.Null(_pane.LastExitCode);
    }

    [AvaloniaFact]
    public void A_completion_queued_for_Command_Assist_is_dropped_when_the_pane_follows_another_shell_and_kept_for_the_same_one()
    {
        MuxClientSession s = StartPane();
        _pane!.ArmShellIntegrationTracker();
        Guid oldShell = Guid.NewGuid(), newShell = Guid.NewGuid();
        using var held = new ManualResetEventSlim();
        Task barrier = _pane.EnqueueShellEventBarrierForTest(() => Task.Run(() => held.Wait(TimeSpan.FromSeconds(30))));

        // The replay's events queue behind the barrier, and the pane reconnects to the same shell: they are still its own.
        _pane.ReconcileStreamStateForTest(s, ReplaySnapshot(oldShell));
        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, ReplaySnapshot(oldShell));
        held.Set();
        barrier.GetAwaiter().GetResult();
        _pane.EnqueueShellEventBarrierForTest(() => Task.CompletedTask).GetAwaiter().GetResult(); // everything queued has run
        Assert.Equal(0, _pane.StaleShellEventsDroppedForTest);

        // The same again, and this time another shell is behind the session id: the old shell's events are dropped.
        using var held2 = new ManualResetEventSlim();
        Task barrier2 = _pane.EnqueueShellEventBarrierForTest(() => Task.Run(() => held2.Wait(TimeSpan.FromSeconds(30))));
        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, ReplaySnapshot(newShell));
        _pane.ResetStreamStateForTest();
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { Shell = new TerminalShellIntegrationState { Stream = Guid.NewGuid() } });
        held2.Set();
        barrier2.GetAwaiter().GetResult();
        _pane.EnqueueShellEventBarrierForTest(() => Task.CompletedTask).GetAwaiter().GetResult();
        PumpUntil(() => _pane.StaleShellEventsDroppedForTest > 0, "the old shell's queued events were dropped by the dispatcher");
    }

    [AvaloniaFact]
    public void A_late_mark_of_a_retired_session_does_not_advance_the_next_streams_count()
    {
        MuxClientSession s = StartPane();
        _pane!.ResetStreamStateForTest();

        var finished = new List<int?>();
        int started = 0;
        _pane.CommandFinished += (_, code) => finished.Add(code);
        _pane.CommandStarted += _ => started++;

        // Output of another session than the pane's, still being parsed when the pane moved on: not counted, and not
        // delivered either (the snapshot of the next stream would raise it again).
        _pane.ProcessAsSessionForTest(new FakeTerminalSession(), PromptStart + "$ " + PromptEnd + "x" + Accepted + "\r\n\u001b]133;D;3\u0007");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, _pane.ShellSeqForTest);
        Assert.Empty(finished);
        Assert.Equal(0, started);

        // The pane's own session's marks count.
        _pane.ProcessAsSessionForTest(s, PromptStart + "$ " + PromptEnd);
        Assert.Equal(2, _pane.ShellSeqForTest);
    }

    [AvaloniaFact]
    public void The_directory_the_parser_reported_before_a_reconnect_is_applied_again_by_the_snapshot()
    {
        MuxClientSession s = StartPane();
        string? reported = null;
        _pane!.Parser!.OnWorkingDirectoryChanged += cwd => reported = cwd;
        _pane.Parser.Process("\u001b]7;file://localhost/srv/before\u0007"); // set by the parser; its post may be dropped with the stream
        Assert.NotNull(reported);
        _pane.ResetStreamStateForTest();

        // The reattach's snapshot says the same directory: it is applied to the new stream, not taken for already applied.
        string? applied = null;
        _pane.Parser.OnWorkingDirectoryChanged += cwd => applied = cwd;
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { WorkingDirectory = reported });

        Assert.Equal(reported, applied);
    }

    [AvaloniaFact]
    public void A_reconnect_with_the_next_prompt_already_printed_goes_on_reading_the_open_commands_output_region()
    {
        MuxClientSession s = StartPane();
        _pane!.SetAgentOutputPanelOpen(true);
        _pane.Parser!.Process(PromptStart + "$ " + PromptEnd + "job" + Accepted + "\r\nOUT\r\n" + PromptStart + "$ " + PromptEnd); // a prompt before the D
        var tracker = _pane.AgentOutputTrackerForTest!;
        tracker.Reset(); // what a reconnect does
        int generation = tracker.GenerationForTest;

        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot
        {
            Shell = new TerminalShellIntegrationState
            {
                Sequence = 5,
                Marks =
                [
                    new TerminalShellLifecycleMark { Sequence = 3, Kind = TerminalShellIntegrationState.PhaseRunning },
                    new TerminalShellLifecycleMark { Sequence = 4, Kind = TerminalShellIntegrationState.PhasePrompt },
                    new TerminalShellLifecycleMark { Sequence = 5, Kind = TerminalShellIntegrationState.PhaseInput },
                ],
            },
        });

        Assert.NotEqual(generation, tracker.GenerationForTest); // the tracker follows the command again
    }

    [AvaloniaFact]
    public void An_explicitly_empty_title_in_skipped_output_is_restored_and_a_title_never_asked_for_is_not_invented()
    {
        MuxClientSession s = StartPane();
        Assert.Null(_pane!.CurrentOscTitle);

        // No title was ever requested: the parser's empty title is the default, and the pane's unset one stays unset.
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty } });
        Dispatcher.UIThread.RunJobs();
        Assert.Null(_pane.CurrentOscTitle);

        // An empty title was requested (and skipped): the pane has it, as it would have from the callback.
        _pane.ReconcileStreamStateForTest(s, new TerminalStateSnapshot { Parser = new AnsiParserState { WindowTitle = string.Empty }, TitleRequested = true });
        PumpUntil(() => _pane.CurrentOscTitle == string.Empty, "the explicitly empty title was restored");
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
    public void A_replayed_finish_does_not_show_the_running_commands_output_as_the_finished_commands()
    {
        MuxClientSession s = StartPane();
        _pane!.SetAgentOutputPanelOpen(true);
        var panel = _pane.AgentOutputForTest!;
        Emit(s.Id, PromptStart + "$ " + PromptEnd + "first" + Accepted + "\r\nFIRST-OUTPUT\r\n");
        Settle(s.Id);
        PumpUntil(() => panel.MarkdownText.Contains("FIRST-OUTPUT", StringComparison.Ordinal) && panel.IsStreaming, "the panel streams the first command's output");

        // Skipped: the first command's end, and a second command that is still running at the snapshot. The output
        // region the restored buffer marks is the second command's.
        FloodThenEmitUnseen(s.Id,
            "\u001b]133;D;0\u0007" + PromptStart + "$ " + PromptEnd + "second" + Accepted + "\r\nSECOND-PARTIAL\r\n");
        var tracker = _pane.AgentOutputTrackerForTest!;
        int readsBefore = tracker.FinalReadsForTest;
        ReleaseAndSettle(s);

        // The first command's replayed finish read nothing off the grid: the region the buffer marks is the running
        // command's. (Asked of the tracker itself: an update it queued could be dropped again before the panel shows it.)
        Assert.Equal(readsBefore, tracker.FinalReadsForTest);
        Assert.False(panel.MarkdownText.Contains("SECOND-PARTIAL", StringComparison.Ordinal) && !panel.IsStreaming);

        // A finish the pane parses itself still reads its region.
        Emit(s.Id, "\u001b]133;D;0\u0007");
        Settle(s.Id);
        Assert.Equal(readsBefore + 1, tracker.FinalReadsForTest);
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

        var finished = new List<int?>();
        int started = 0;
        _pane.CommandFinished += (_, code) => finished.Add(code);
        _pane.CommandStarted += _ => started++;
        _pane.TermView.Focus();
        _window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Dispatcher.UIThread.RunJobs();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.Equal(first.Id, again.Id);
        PumpUntil(() => again.IsAttached && _pane.CurrentOscTitle == "while away", "the reattach restored the title");
        Settle(again.Id); // the title is posted before the rest is reconciled: wait for the delivery, then run what it queued

        Assert.NotEqual(attachedCwd, m.Cwd);
        Assert.Equal(m.Cwd, _pane.CurrentWorkingDirectory);
        Assert.Equal(TerminalShellIntegrationState.PhaseInput, _pane.ShellPhaseForTest);
        ShellIntegrationMark mark = Assert.NotNull(_pane.Buffer!.CommandStartMark);
        Assert.True(_pane.Buffer.IsAcceptingCommandInput);
        Assert.True(GridQueryReader.TryReadCommandLine(_pane.Buffer, mark, out GridCommandLine line));
        Assert.Equal("back", line.Text);
        Assert.Equal(0, _pane.LastExitCode); // the last command's exit code, as the daemon recorded it

        // It is the same shell, and the pane had seen that command start: its end is that command's end, not a
        // command the pane never saw (which would be replayed as a start and an end, and kept out of history).
        Assert.Equal([0], finished);
        Assert.Equal(0, started);
    }
}
