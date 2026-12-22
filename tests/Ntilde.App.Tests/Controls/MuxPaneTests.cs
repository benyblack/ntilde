using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Ntilde.Controls;
using Ntilde.Mux;
using Ntilde.Mux.Daemon;
using Ntilde.Mux.Tests.Support;
using Ntilde.Pty;
using Ntilde.Shell.Mux;
using Ntilde.Shell;
using Ntilde.Tests.Shell.Mux;
using Ntilde.VT;
using Ntilde.VT.Tests;
using Ntilde.VT.Tests.StateTransfer;
using Xunit;

namespace Ntilde.Tests.Controls;

/// <summary>
/// A TerminalPane backed by a real MuxServer over an in-memory transport (Phase 2 spec §8): the
/// pane's buffer and parser must end every scenario equal to the daemon's.
/// </summary>
public sealed class MuxPaneTests : IDisposable
{
    private readonly MuxTestHost _mux = new();
    private readonly MuxConnectionHost _host;
    private readonly MuxTerminalSessionFactory _factory;
    private TerminalPane? _pane;
    private Avalonia.Controls.Window? _window;
    private MuxConnectionHost? _imageHost;

    public MuxPaneTests()
    {
        _host = new MuxConnectionHost(ct => MuxClient.ConnectAsync(_mux.Listener.Connect(), null, ct), "test", null);
        _factory = new MuxTerminalSessionFactory(_host, new RecordingSessionFactory(new FakeTerminalSession()), null);
    }

    public void Dispose()
    {
        if (_window is not null)
        {
            _window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        _pane?.Dispose();
        _imageHost?.Dispose();
        _host.Dispose();
        _mux.Dispose();
    }

    private static void PumpUntil(Func<bool> condition, string because, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Timed out waiting until {because}.");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
    }

    private MuxClientSession StartPane(TerminalSettings? settings = null, ITerminalSessionFactory? factory = null)
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        if (settings is not null)
        {
            settings.CommandAssistShellIntegrationEnabled = false;
            _pane.ApplySettings(settings);
        }
        _pane.SessionFactory = factory ?? _factory;
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        var session = Assert.IsType<MuxClientSession>(_pane.Session);
        PumpUntil(() => session.IsAttached, "the pane attached");
        return session;
    }

    /// <summary>
    /// A pane in a shown window, spawned the way a real launch spawns it. Needed wherever the pane
    /// calls InitializeSession itself (Reconnect): an unhosted TermView has a 0x0 grid, and
    /// InitializeSession returns early on that (see TerminalPaneSshDisconnectTests).
    /// </summary>
    private MuxClientSession StartHostedPane(ITerminalSessionFactory? factory = null, TerminalSettings? settings = null)
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        if (settings is not null)
        {
            settings.CommandAssistShellIntegrationEnabled = false;
            _pane.ApplySettings(settings);
        }
        _pane.SessionFactory = factory ?? _factory;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => _pane.Session is MuxClientSession { IsAttached: true }, "the hosted pane attached");
        return (MuxClientSession)_pane.Session!;
    }

    /// <summary>Enter through Avalonia's real input pipeline: focused TerminalView first, pane second.</summary>
    private void PressEnter()
    {
        _pane!.TermView.Focus();
        Assert.True(_pane.IsKeyboardFocusWithin);
        _window!.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Dispatcher.UIThread.RunJobs();
    }

    private void Settle(Guid id)
    {
        MuxClient client = (_imageHost ?? _host).CurrentClient!; // the host the pane uses
        Task.Run(() => _mux.SettleAsync(id, client)).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }

    private void SettleAndAssertEqual(Guid id, string because)
    {
        Settle(id);
        HeadlessTerminalSession m = _mux.Mux(id);
        TerminalStateAssert.AssertEquivalent($"[{because}]", m.Buffer, m.Parser, _pane!.Buffer!, _pane.Parser!);
    }

    [AvaloniaFact]
    public void HistorySettingIsForwardedAtSpawnAndRaisedByLiveSettingsChanges()
    {
        var session = StartPane(new TerminalSettings { MaxHistory = 30_000 });
        Settle(session.Id);
        Assert.Equal(30_000, _mux.Mux(session.Id).HistoryRetentionRows);
        Assert.Equal(30_000, _mux.Factory.Requests.Last().MaxHistory);
        _pane!.ApplySettings(new TerminalSettings { MaxHistory = 60_000 });
        Settle(session.Id);
        Assert.Equal(60_000, _mux.Mux(session.Id).HistoryRetentionRows);
        _pane.ApplySettings(new TerminalSettings { MaxHistory = 500 });
        Settle(session.Id);
        Assert.Equal(60_000, _mux.Mux(session.Id).HistoryRetentionRows);
        Assert.Equal(500, _pane.Buffer!.MaxHistory);
    }

    [AvaloniaFact]
    public void HistorySettingsChangedDuringAttachReachTheDaemonAfterAttachment()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        var factory = new AfterFirstCreateFactory(_factory, () =>
        {
            Guid id = Assert.Single(_mux.Server.GetSessionIds());
            int calls = 0;
            _mux.Fake(id).OnResizeCalled = (_, _) =>
            {
                if (Interlocked.Increment(ref calls) != 1) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5), ct)) throw new TimeoutException("Resize was not released.");
            };
            _mux.Mux(id).PostResize(81, 24, null);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), ct));
        });
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = factory;
        _pane.CreateAndWireParser();
        int attached = 0;
        _pane.PersistentSessionAttached += _ => attached++;
        MuxClientSession session;
        try
        {
            _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
            session = Assert.IsType<MuxClientSession>(_pane.Session);
            Assert.False(session.IsAttached);
            _pane.ApplySettings(new TerminalSettings { MaxHistory = 60_000, CommandAssistShellIntegrationEnabled = false });
        }
        finally { release.Set(); }
        PumpUntil(() => attached == 1, "the pane completed attachment");
        Settle(session.Id);
        Assert.Equal(60_000, _mux.Mux(session.Id).HistoryRetentionRows);
        Assert.Equal(60_000, _pane.Buffer!.MaxHistory);
    }

    [AvaloniaFact]
    public void ReattachRestoresTheBoundedTailWhileTheDaemonRetainsTheConfiguredHistory()
    {
        var first = StartHostedPane(settings: new TerminalSettings { MaxHistory = 100_000 });
        _mux.Fake(first.Id).EmitInChunks(System.Text.Encoding.UTF8.GetBytes(string.Concat(
            Enumerable.Range(0, 25_000).Select(i => $"reattach row {i:D5}\r\n"))), 64 * 1024);
        Settle(first.Id);
        Assert.True(_pane!.Buffer!.Scrollback.Count > 24_000);
        Assert.Single(_pane.Buffer.FindMatches("reattach row 00000", false, true));
        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane.Buffer).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");
        PressEnter();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.Equal(first.Id, again.Id);
        PumpUntil(() => again.IsAttached && _pane.Buffer.Scrollback.Count == 20_000, "the bounded snapshot replaced the pane");
        Settle(first.Id);
        Assert.Equal(100_000, _mux.Mux(first.Id).HistoryRetentionRows);
        Assert.Single(_mux.Mux(first.Id).Buffer.FindMatches("reattach row 00000", false, true));
        Assert.Empty(_pane.Buffer.FindMatches("reattach row 00000", false, true));
        Assert.Single(_pane.Buffer.FindMatches("reattach row 24999", false, true));
        Assert.Equal(20_000, again.HistoryLimits!.MaxAttachRows);
    }

    [AvaloniaFact]
    [Trait("Category", "Regression")]
    public void Reattach_carries_the_title_stack_so_the_pane_and_daemon_restore_the_same_raw_title()
    {
        // #830: Vim saves the title in one attach and restores it after a reattach.
        MuxClientSession first = StartHostedPane();
        _mux.Fake(first.Id).Emit("\u001b]2;  shell title  \a\u001b[22;0t\u001b[?1049h\u001b]2;file.txt - VIM\a");
        SettleAndAssertEqual(first.Id, "the save reached both parsers");
        Assert.Equal("file.txt - VIM", _pane!.CurrentOscTitle);
        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");
        PressEnter();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.Equal(first.Id, again.Id);
        PumpUntil(() => again.IsAttached && !BufferText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the reattach snapshot replaced the pane");
        SettleAndAssertEqual(first.Id, "the snapshot carried the saved title");

        _mux.Fake(first.Id).Emit("\u001b[?1049l\u001b[23;0t");
        SettleAndAssertEqual(first.Id, "the restore reached both parsers");
        PumpUntil(() => _pane.CurrentOscTitle == "  shell title  ", "the pane restored the raw title");
        Assert.Equal("  shell title  ", _pane.GetBaseTabTitle());
        Assert.Equal("  shell title  ", _mux.Mux(first.Id).Title);
    }

    [AvaloniaFact]
    public void Spawn_attach_and_output_leave_the_pane_buffer_equal_to_the_mux()
    {
        MuxClientSession s = StartPane();
        _mux.Fake(s.Id).Emit("hello\r\n\x1b[31mred\x1b[0m world\r\n");
        SettleAndAssertEqual(s.Id, "after output");
        Assert.Contains("red world", BufferText(_pane!.Buffer!));
    }

    [AvaloniaFact]
    public void Mux_panes_decode_SIXEL_only_and_keep_other_transports_disabled()
    {
        StartPane();
        Assert.True(Assert.IsType<Ntilde.Rendering.SkiaImageDecoder>(_pane!.Parser!.ImageDecoder).DeferSixelDecoding);
        Assert.False(_pane.Parser.AllowNonSixelImages);
        Assert.False(_pane.Parser.AllowNativeKittyGraphics);
        Assert.Null(_pane.Parser.ReadFileBytes);
        Assert.True(_pane.TermView.DefersBufferResizeToSession);
    }

    [AvaloniaFact]
    public void A_pane_whose_daemon_carries_images_places_Kitty_and_iTerm2_images_as_the_daemon_does()
    {
        // #838: the GUI offers the image policy, so its new sessions carry Kitty and iTerm2 images. The pane's parser
        // decides every image as the daemon's does, from the image headers, and the GUI decodes only for display.
        _imageHost = new MuxConnectionHost(ct => MuxClient.ConnectAsync(_mux.Listener.Connect(),
            new MuxClientOptions { MaxImagePolicy = PersistentImagePolicy.EnabledVersion }, ct), "test", null);
        MuxClientSession s = StartPane(factory: new MuxTerminalSessionFactory(_imageHost, new RecordingSessionFactory(new FakeTerminalSession()), null));

        Assert.Equal(PersistentImagePolicy.FileTransportImagesVersion, s.RequiredImagePolicy);   // the negotiated maximum, which now carries Kitty animation (#1017), frame composition (#1027), Unicode placeholders (#989) and file transport (#887)
        Assert.Equal(s.RequiredImagePolicy, _mux.Mux(s.Id).RequiredImagePolicy);
        Assert.True(_pane!.Parser!.AllowNonSixelImages);
        Assert.True(_pane.Parser.RetainImageSources);
        Assert.True(_pane.Parser.AllowNativeKittyGraphics);
        Assert.True(_pane.Parser.AllowITerm2Multipart);
        Assert.True(_pane.Parser.RetainedAnimation);
        Assert.NotNull(_pane.Parser.ReadFileBytes); // t=f: the pane takes what the daemon read for it, it never opens the path itself (#887)

        string png = TestImages.PngBase64(12, 12);
        _mux.Fake(s.Id).Emit("\x1b_Ga=T,i=1,f=100;" + TestImages.PngBase64(20, 20) + "\x1b\\\r\n"
            + "\x1b]1337;File=inline=1;width=4:" + TestImages.PngBase64(10, 10) + "\a"
            + "\x1b]1337;MultipartFile=inline=1;width=3\a\x1b]1337;FilePart=" + png[..20] + "\a\x1b]1337;FilePart=" + png[20..] + "\a\x1b]1337;FileEnd\a");
        SettleAndAssertEqual(s.Id, "after Kitty and iTerm2 images");
        Assert.Equal(3, _pane.Buffer!.Images.Count);

        // #887: a Kitty file transmit. Only the daemon reads the file; the pane places the very image it was told the daemon read.
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ntilde-mux-pane-" + Guid.NewGuid().ToString("N") + ".png");
        System.IO.File.WriteAllBytes(file, Convert.FromBase64String(TestImages.PngBase64(16, 16)));
        try
        {
            _mux.Fake(s.Id).Emit("\x1b_Ga=T,i=7,t=f,f=100;" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(file)) + "\x1b\\\r\n");
            SettleAndAssertEqual(s.Id, "after a Kitty file transmit");
            Assert.Equal(4, _pane.Buffer.Images.Count);
        }
        finally { System.IO.File.Delete(file); }
    }

    [AvaloniaFact]
    public void A_stream_resize_resizes_the_pane_buffer_and_the_view_records_it()
    {
        MuxClientSession s = StartPane();
        _mux.Mux(s.Id).PostResize(100, 30, null);
        PumpUntil(() => _pane!.Buffer!.Cols == 100 && _pane.Buffer.Rows == 30, "the stream resize reached the pane");
        PumpUntil(() => _pane!.TermView.LastDispatchedGridForTest == (100, 30), "the view recorded the session's resize");
        SettleAndAssertEqual(s.Id, "after stream resize");
    }

    [AvaloniaFact]
    public void A_resize_storm_ends_with_equal_state()
    {
        MuxClientSession s = StartPane();
        for (int i = 0; i < 40; i++)
        {
            s.Resize(60 + i % 30, 20 + i % 10);
            _mux.Fake(s.Id).Emit($"line {i}\r\n");
        }

        SettleAndAssertEqual(s.Id, "after the storm");
    }

    [AvaloniaFact]
    public void A_resize_storm_through_a_hosted_TerminalView_ends_with_equal_state()
    {
        // The real path: layout → TerminalView (deferred) → OnResize → Session.Resize → server →
        // ResizeEvent → StreamResize → pane buffer. Ready spawns the session like a real launch.
        MuxClientSession s = StartHostedPane();
        for (int i = 0; i < 25; i++)
        {
            _pane!.TermView.ReleaseResizeThrottleForTest();
            _window!.Width = 500 + (i * 37 % 400);
            _window.Height = 300 + (i * 23 % 200);
            Dispatcher.UIThread.RunJobs();
            _mux.Fake(s.Id).Emit($"storm {i} " + new string('x', i * 3) + "\r\n");
        }

        SettleAndAssertEqual(s.Id, "after a layout-driven resize storm");
        Assert.True(_mux.Fake(s.Id).Resizes.Count > 1, "the layout storm reached the shell as resizes");
        Assert.Equal((_pane!.Buffer!.Cols, _pane.Buffer.Rows), _pane.TermView.LastDispatchedGridForTest);
    }

    [AvaloniaFact]
    public void Disconnect_writes_the_banner_and_does_not_raise_ProcessExited()
    {
        StartPane();
        int exited = 0;
        _pane!.ProcessExited += (_, _) => exited++;
        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the banner is shown");
        Assert.Equal(0, exited);
        Assert.True(TerminalPane.ShouldReconnectOnEnter(_pane.Session));
    }

    [AvaloniaFact]
    public void Reattaching_a_GUI_pane_restores_the_retained_image_without_new_image_output()
    {
        MuxClientSession first = StartHostedPane();
        _mux.Fake(first.Id).Emit("before\r\n\x1b[?80h\x1bPq#1;2;100;0;0#1!30~\x1b\\");
        Settle(first.Id);
        var oldImage = Assert.Single(_pane!.Buffer!.Images);
        Assert.IsType<Ntilde.Rendering.DeferredSixelImage>(oldImage.ImageHandle);
        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the disconnect banner appeared");
        PressEnter();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.Equal(first.Id, again.Id);
        PumpUntil(() => again.IsAttached && !BufferText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the reattach snapshot replaced the pane");
        SettleAndAssertEqual(first.Id, "the GUI restored source and placement before any later image output");
        var restored = Assert.Single(_pane.Buffer!.Images);
        Assert.IsType<Ntilde.Rendering.DeferredSixelImage>(restored.ImageHandle);
        Assert.NotSame(oldImage.ImageHandle, restored.ImageHandle);
        Assert.Equal("q#1;2;100;0;0#1!30~", restored.SixelSource?.Data);
    }

    [AvaloniaFact]
    public void Enter_after_a_disconnect_reattaches_the_same_session_and_replaces_the_banner()
    {
        MuxClientSession s = StartHostedPane();
        _mux.Fake(s.Id).Emit("before\r\n");
        Settle(s.Id);
        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane!.Buffer!).Contains("[Multiplexer disconnected]"), "the banner is shown");

        // A disconnected session still reports IsProcessRunning, so the view must not be the one
        // that consumes Enter (it would send "\r" into a dead connection).
        PressEnter();
        var again = Assert.IsType<MuxClientSession>(_pane!.Session);
        Assert.Equal(s.Id, again.Id);
        PumpUntil(() => again.IsAttached, "reattached");
        // IsAttached flips when DeliverSnapshot publishes the attach offset, which is just BEFORE it
        // raises SnapshotReceived on the delivery thread - so it does not yet mean the snapshot has
        // replaced the banner-polluted buffer. Wait for the replacement itself (a snapshot that never
        // replaces the buffer still fails, on the timeout).
        PumpUntil(() => BufferText(_pane.Buffer!) is var text && !text.Contains("[Multiplexer disconnected]") && text.Contains("before"),
            "the reattach snapshot replaced the banner");
        SettleAndAssertEqual(s.Id, "after reattach");
    }

    [AvaloniaFact]
    public void Disconnect_then_Enter_with_session_gone_spawns_fresh_and_raises_the_lost_notice()
    {
        MuxClientSession s = StartHostedPane();
        var notices = RecordNotices();
        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane!.Buffer!).Contains("[Multiplexer disconnected]"), "the banner is shown");
        _mux.Server.KillAllSessions();

        _pane!.Reconnect();
        var fresh = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.NotEqual(s.Id, fresh.Id);
        PumpUntil(() => notices.Count == 1, "the lost notice is raised");
        Assert.Equal((TerminalPane.MuxPreviousLostNoticeTitle, TerminalPane.MuxPreviousLostBanner), notices.Single());
        // Never into the buffer: the new shell's first frame would paint over it.
        Settle(fresh.Id);
        Assert.DoesNotContain(TerminalPane.MuxPreviousLostBanner, BufferText(_pane.Buffer!));
    }

    /// <summary>
    /// A shown pane restoring <paramref name="id"/>, as the startup restore builds it; returns once it has said its
    /// session attached. A lost notice is raised just before that, in the same UI-thread callback, so by then
    /// <paramref name="notices"/> holds any there will be.
    /// </summary>
    private MuxClientSession StartRestoringPane(Guid id, bool quiet, out System.Collections.Generic.List<(string Title, string Message)> notices)
    {
        _pane = new TerminalPane("scripted") { MuxSessionIdToRestore = id, MuxQuietPreviousLost = quiet };
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        notices = RecordNotices();
        int attached = 0;
        _pane.PersistentSessionAttached += _ => attached++;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => attached == 1, "the restored pane attached");
        return Assert.IsType<MuxClientSession>(_pane.Session);
    }

    /// <summary>Spec R2: after a reboot the lost session is expected, so its fresh shell starts with no notice and no banner.</summary>
    [AvaloniaFact]
    public void A_quiet_restore_whose_session_is_gone_starts_a_fresh_shell_with_no_notice()
    {
        Guid gone = Guid.NewGuid();
        MuxClientSession fresh = StartRestoringPane(gone, quiet: true, out var notices);

        Assert.NotEqual(gone, fresh.Id);
        Assert.Empty(notices);
        Settle(fresh.Id);
        Assert.DoesNotContain(TerminalPane.MuxPreviousLostBanner, BufferText(_pane!.Buffer!));
        Assert.False(_pane.MuxQuietPreviousLost); // spent on this restore
    }

    /// <summary>Without the reboot rule a restore that finds its session gone says so, as a notice and never in the buffer.</summary>
    [AvaloniaFact]
    public void A_restore_whose_session_is_gone_raises_the_lost_notice()
    {
        Guid gone = Guid.NewGuid();
        MuxClientSession fresh = StartRestoringPane(gone, quiet: false, out var notices);

        Assert.NotEqual(gone, fresh.Id);
        Assert.Equal((TerminalPane.MuxPreviousLostNoticeTitle, TerminalPane.MuxPreviousLostBanner), Assert.Single(notices));
        Settle(fresh.Id);
        Assert.DoesNotContain(TerminalPane.MuxPreviousLostBanner, BufferText(_pane!.Buffer!));
    }

    /// <summary>
    /// Spec R2's other half: the quiet covers the restore only. The fresh shell lost later in this boot (the daemon
    /// died since) is announced as today.
    /// </summary>
    [AvaloniaFact]
    public void A_quiet_restore_does_not_silence_a_later_loss()
    {
        MuxClientSession fresh = StartRestoringPane(Guid.NewGuid(), quiet: true, out var notices);
        Assert.Empty(notices);

        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane!.Buffer!).Contains("[Multiplexer disconnected]"), "the banner is shown");
        _mux.Server.KillAllSessions();
        _pane!.Reconnect();

        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.NotEqual(fresh.Id, again.Id);
        PumpUntil(() => notices.Count == 1, "the later loss is announced");
        Assert.Equal((TerminalPane.MuxPreviousLostNoticeTitle, TerminalPane.MuxPreviousLostBanner), notices.Single());
    }

    /// <summary>
    /// A daemon not up yet when a quiet restore runs keeps the id for Enter's retry
    /// (<see cref="An_unreachable_daemon_on_restore_keeps_the_id_and_Enter_reattaches_it"/>); the retry is still that
    /// restore, so a session the reboot ended is still not announced.
    /// </summary>
    [AvaloniaFact]
    public void A_quiet_restore_stays_quiet_through_an_unreachable_daemon()
    {
        bool reachable = false;
        using var gatedHost = new MuxConnectionHost(
            ct => Volatile.Read(ref reachable)
                ? MuxClient.ConnectAsync(_mux.Listener.Connect(), null, ct)
                : throw new MuxUnavailableException("daemon not ready"),
            "test", null)
        { FailureCooldown = TimeSpan.Zero };
        var factory = new MuxTerminalSessionFactory(gatedHost, new RecordingSessionFactory(new FakeTerminalSession()), null) { ConnectTimeout = TimeSpan.FromSeconds(2) };
        Guid gone = Guid.NewGuid();
        _pane = new TerminalPane("scripted") { MuxSessionIdToRestore = gone, MuxQuietPreviousLost = true };
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = factory;
        var notices = RecordNotices();
        int attached = 0;
        _pane.PersistentSessionAttached += _ => attached++;
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains(TerminalPane.MuxUnreachableBanner), "the not-reachable banner is shown");
        Assert.Equal(gone, _pane.MuxSessionIdToRestore);
        Assert.True(_pane.MuxQuietPreviousLost);

        Volatile.Write(ref reachable, true);
        PressEnter();

        var fresh = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.NotEqual(gone, fresh.Id);
        PumpUntil(() => attached == 1, "the fresh shell attached");
        Assert.Empty(notices);
        Assert.False(_pane.MuxQuietPreviousLost);
    }

    [AvaloniaFact]
    public void Late_snapshot_after_pane_dispose_is_ignored()
    {
        // Controller ruling R1: detach first and let nothing be in flight, so the only thing that can
        // resize the buffer afterwards is the late HandleMuxSnapshot call itself.
        MuxClientSession s = StartPane();
        TerminalBuffer buffer = _pane!.Buffer!;
        _pane.DetachFromUiThread()?.Dispose();
        Settle(s.Id);
        (int cols, int rows) = (buffer.Cols, buffer.Rows);

        HeadlessTerminalSession m = _mux.Mux(s.Id);
        m.PostResize(120, 40, null);
        Task.Run(() => m.FlushAsync()).GetAwaiter().GetResult();
        TerminalStateSnapshot snapshot = Task.Run(() => m.InvokeAsync(() => m.CaptureSnapshot(100))).GetAwaiter().GetResult();
        Assert.Equal((120, 40), (snapshot.Cols, snapshot.Rows));
        Assert.NotEqual((120, 40), (cols, rows));

        _pane.HandleMuxSnapshot(s, snapshot); // must not touch the buffer
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((cols, rows), (buffer.Cols, buffer.Rows));
    }

    [AvaloniaFact]
    public void A_snapshot_restore_clears_a_selection_made_on_the_rows_it_replaces()
    {
        MuxClientSession s = StartPane();
        HeadlessTerminalSession m = _mux.Mux(s.Id);
        _mux.Fake(s.Id).Emit("selected text\r\n");
        SettleAndAssertEqual(s.Id, "before the resync");
        _pane!.TermView.SetSelectionForTest(0, 0, 0, 7);
        Assert.True(_pane.TermView.HasSelection());

        // What a resync delivers: every row is replaced, so the positions the selection names hold other text.
        TerminalStateSnapshot snapshot = Task.Run(() => m.InvokeAsync(() => m.CaptureSnapshot(100))).GetAwaiter().GetResult();
        _pane.HandleMuxSnapshot(s, snapshot);
        Dispatcher.UIThread.RunJobs();

        Assert.False(_pane.TermView.HasSelection());
        Assert.True(s.IsAttached);
    }

    [AvaloniaFact]
    public void A_resync_the_pane_cannot_restore_makes_it_let_go_of_the_session()
    {
        // A snapshot for a session the pane already shows is a resync (the daemon skipped output this window was too
        // far behind to be sent): the stream goes on from its position. A pane that could not restore it is not at
        // that position, so it must stop following rather than parse what comes next into the wrong state.
        MuxClientSession s = StartPane();
        HeadlessTerminalSession m = _mux.Mux(s.Id);
        _mux.Fake(s.Id).Emit("before\r\n");
        SettleAndAssertEqual(s.Id, "before the resync");
        TerminalStateSnapshot snapshot = Task.Run(() => m.InvokeAsync(() => m.CaptureSnapshot(100))).GetAwaiter().GetResult();
        snapshot.Rows = 0; // no restore accepts it

        _pane!.HandleMuxSnapshot(s, snapshot);

        Assert.False(s.IsAttached);
        PumpUntil(() => BufferText(_pane.Buffer!).Contains(TerminalPane.MuxDisconnectedBanner), "the pane says it let go");
        PumpUntil(() => m.AttachedClients == 0, "the daemon no longer sends to it");
        Assert.False(m.IsExited); // the shell keeps running in the daemon, for Enter to reattach

        _mux.Fake(s.Id).Emit("AFTER-THE-FAILED-RESYNC\r\n");
        Task.Run(() => m.FlushAsync()).GetAwaiter().GetResult();
        Settle(s.Id);
        Assert.DoesNotContain("AFTER-THE-FAILED-RESYNC", BufferText(_pane.Buffer!));
    }

    [AvaloniaFact]
    public void An_unreachable_daemon_gives_a_local_session_and_the_unavailable_notice()
    {
        using var deadHost = new MuxConnectionHost(_ => throw new MuxUnavailableException("down"), "x", null);
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = new MuxTerminalSessionFactory(deadHost, new RecordingSessionFactory(new FakeTerminalSession()), null)
        { ConnectTimeout = TimeSpan.FromMilliseconds(300) };
        var notices = RecordNotices();
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        Assert.IsType<FakeTerminalSession>(_pane.Session);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((TerminalPane.MuxUnavailableNoticeTitle, TerminalPane.MuxUnavailableBanner), notices.Single());
        Assert.DoesNotContain(TerminalPane.MuxUnavailableBanner, BufferText(_pane.Buffer!));
        Assert.False(_pane.TermView.DefersBufferResizeToSession);
        Assert.Null(_pane.MuxEndpoint);
    }

    /// <summary>Final-fix item 10: a version mismatch keeps the constant message and adds the kill-server hint as a second line.</summary>
    [AvaloniaFact]
    public void A_version_mismatch_notice_adds_the_kill_server_hint()
    {
        using var mismatchHost = new MuxConnectionHost(
            _ => throw new MuxUnavailableException("different version", versionMismatch: true), "x", null);
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = new MuxTerminalSessionFactory(mismatchHost, new RecordingSessionFactory(new FakeTerminalSession()), null)
        { ConnectTimeout = TimeSpan.FromSeconds(2) };
        var notices = RecordNotices();
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        Dispatcher.UIThread.RunJobs();

        (string title, string message) = Assert.Single(notices);
        Assert.Equal(TerminalPane.MuxUnavailableNoticeTitle, title);
        Assert.Equal($"{TerminalPane.MuxUnavailableBanner}\n{TerminalPane.MuxVersionMismatchHint}", message);
        Assert.Contains("ntilde mux kill-server", message);
        Assert.DoesNotContain("kill-server", BufferText(_pane.Buffer!));
    }

    /// <summary>Task 22: an orphaned daemon (lock held, nothing reachable) gets its own notice, and the local fallback stays.</summary>
    [AvaloniaFact]
    public void An_orphaned_daemon_gives_a_local_session_and_the_multiplexer_notice()
    {
        using var orphanHost = new MuxConnectionHost(
            _ => throw new MuxUnavailableException("cannot be reached", orphanedDaemon: true), "x", null);
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = new MuxTerminalSessionFactory(orphanHost, new RecordingSessionFactory(new FakeTerminalSession()), null)
        { ConnectTimeout = TimeSpan.FromSeconds(2) };
        var notices = RecordNotices();
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        Dispatcher.UIThread.RunJobs();

        Assert.IsType<FakeTerminalSession>(_pane.Session);
        Assert.Equal((TerminalPane.MuxOrphanedNoticeTitle, TerminalPane.MuxOrphanedBanner), Assert.Single(notices));
        Assert.Equal("Multiplexer", TerminalPane.MuxOrphanedNoticeTitle);
    }

    [AvaloniaFact]
    public void A_restoring_pane_facing_an_orphaned_daemon_keeps_its_id_and_raises_the_multiplexer_notice()
    {
        // At launch most panes are restoring: the window must hear about the orphan from them too.
        Guid id = Guid.NewGuid();
        using var orphanHost = new MuxConnectionHost(
            _ => throw new MuxUnavailableException("cannot be reached", orphanedDaemon: true), "x", null);
        _pane = new TerminalPane("scripted") { MuxSessionIdToRestore = id };
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = new MuxTerminalSessionFactory(orphanHost, new RecordingSessionFactory(new FakeTerminalSession()), null)
        { ConnectTimeout = TimeSpan.FromSeconds(2) };
        var notices = RecordNotices();
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains(TerminalPane.MuxUnreachableBanner), "the not-reachable banner is shown");
        PumpUntil(() => notices.Count > 0, "the notice is raised");

        Assert.Null(_pane.Session);
        Assert.Equal(id, _pane.MuxSessionIdToRestore);
        Assert.Equal((TerminalPane.MuxOrphanedNoticeTitle, TerminalPane.MuxOrphanedBanner), Assert.Single(notices));
    }

    [AvaloniaFact]
    public void A_plain_unavailable_notice_has_no_kill_server_hint()
    {
        using var deadHost = new MuxConnectionHost(_ => throw new MuxUnavailableException("down"), "x", null);
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = new MuxTerminalSessionFactory(deadHost, new RecordingSessionFactory(new FakeTerminalSession()), null)
        { ConnectTimeout = TimeSpan.FromSeconds(2) };
        var notices = RecordNotices();
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(TerminalPane.MuxUnavailableBanner, Assert.Single(notices).Message);
        Assert.DoesNotContain("kill-server", BufferText(_pane.Buffer!));
    }

    /// <summary>
    /// Final-fix item 12: a mux pane whose reconnect spawn fails (an early return out of
    /// InitializeSessionCore) must not leave the view deferring buffer resizes to a session that is gone.
    /// </summary>
    [AvaloniaFact]
    public void A_failed_respawn_after_a_mux_session_stops_deferring_resizes()
    {
        var factory = new ThrowAfterFirstFactory(_factory);
        MuxClientSession s = StartHostedPane(factory);
        Assert.True(_pane!.TermView.DefersBufferResizeToSession);
        _host.CurrentClient!.Dispose();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains("[Multiplexer disconnected]"), "the banner is shown");

        _pane.Reconnect();
        Dispatcher.UIThread.RunJobs();

        Assert.True(factory.Calls >= 2, "the reconnect reached the factory");
        Assert.False(_pane.TermView.DefersBufferResizeToSession);
        Assert.NotSame(s, _pane.Session);
    }

    /// <summary>
    /// The connection can drop after the snapshot is on screen (<see cref="MuxClientSession.IsAttached"/> is true) and
    /// before the attach call has returned. The attach then fails too, and the pane can hear of that first, ahead of
    /// Disconnected. It is still a dropped connection: the same banner, and Enter must reattach rather than be typed
    /// into the dead session.
    /// </summary>
    [AvaloniaFact]
    [Trait("Category", "Regression")]
    public void A_drop_that_fails_the_attach_first_is_shown_as_a_disconnect_and_Enter_reattaches()
    {
        using var restored = new ManualResetEventSlim();
        using var attachFailed = new ManualResetEventSlim();
        using var bannerShown = new ManualResetEventSlim();
        MuxClientSession s = StartHostedPane(new HeldAttachFactory(_factory, restored, attachFailed));
        PumpUntil(() => restored.IsSet, "the snapshot is on screen, with the attach still pending");
        MuxClient client = _host.CurrentClient!;
        bool attachedWhenBannerShown = false;
        client.BeforeSessionsToldForTest = () =>
        {
            attachFailed.Set();
            bannerShown.Wait(TimeSpan.FromSeconds(10));
            attachedWhenBannerShown = s.IsAttached;
        };

        // Off the UI thread, as a real drop is: the pane handles the failed attach while Disconnected is held back.
        Task drop = Task.Run(client.Dispose, TestContext.Current.CancellationToken);
        PumpUntil(() => BufferText(_pane!.Buffer!).Contains("[Multiplexer "), "a banner is shown");
        bannerShown.Set();
        PumpUntil(() => drop.IsCompleted, "the drop has been delivered");
        Dispatcher.UIThread.RunJobs();

        Assert.True(attachedWhenBannerShown, "the banner was written before the session heard of the drop");
        string text = BufferText(_pane!.Buffer!);
        Assert.Contains("[Multiplexer disconnected]", text);
        Assert.DoesNotContain("attach failed", text);

        PressEnter();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.NotSame(s, again);
        Assert.Equal(s.Id, again.Id);
        PumpUntil(() => again.IsAttached, "reattached");
    }

    /// <summary>
    /// Holds the first session's attach open on the delivery thread, once the pane has restored its snapshot, until
    /// <paramref name="release"/>: the window between IsAttached and the attach call's return. (Not until the connection
    /// is gone: the delivery thread could then still complete the attach before the drop fails it.)
    /// </summary>
    private sealed class HeldAttachFactory(IPersistentSessionFactory inner, ManualResetEventSlim restored, ManualResetEventSlim release) : IPersistentSessionFactory
    {
        private int _calls;

        public ITerminalSession Create(TerminalSessionRequest request) => CreatePersistent(request).Session!;

        public PersistentSessionResult CreatePersistent(TerminalSessionRequest request)
        {
            PersistentSessionResult result = inner.CreatePersistent(request);
            if (Interlocked.Increment(ref _calls) == 1)
            {
                var session = Assert.IsType<MuxClientSession>(result.Session);
                // Subscribed only now, so it runs after the pane's own handler, which the pane wired before attaching.
                session.AfterSnapshotPublishedForTest = () => session.SnapshotReceived += _ =>
                {
                    restored.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                };
            }

            return result;
        }
    }

    /// <summary>The first CreatePersistent goes to the real factory; every later one throws.</summary>
    private sealed class ThrowAfterFirstFactory(IPersistentSessionFactory inner) : IPersistentSessionFactory
    {
        public int Calls;

        public ITerminalSession Create(TerminalSessionRequest request) => CreatePersistent(request).Session!;

        public PersistentSessionResult CreatePersistent(TerminalSessionRequest request)
        {
            if (Interlocked.Increment(ref Calls) == 1) return inner.CreatePersistent(request);
            throw new InvalidOperationException("scripted spawn failure");
        }
    }

    [AvaloniaFact]
    public void A_real_exit_goes_through_the_normal_exit_path()
    {
        MuxClientSession s = StartPane();
        int exited = 0;
        _pane!.ProcessExited += (_, _) => exited++;
        _mux.Fake(s.Id).Exit(0);
        PumpUntil(() => exited == 1, "ProcessExited fired");
    }

    [AvaloniaFact]
    public void The_restore_id_is_passed_once_as_ExistingMuxSessionId()
    {
        MuxClientSession first = StartPane();
        Guid id = first.Id;
        Assert.Equal("local", _pane!.MuxEndpoint); // the endpoint identity (Phase 4 spec §5), not the host's label
        _pane.Dispose();

        _pane = new TerminalPane { MuxSessionIdToRestore = id };
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        Assert.Equal(id, Assert.IsType<MuxClientSession>(_pane.Session).Id);
        Assert.Null(_pane.MuxSessionIdToRestore);
    }

    [AvaloniaFact]
    public void A_successful_attach_raises_PersistentSessionAttached_once()
    {
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = _factory;
        int attached = 0;
        _pane.PersistentSessionAttached += _ => attached++;
        _pane.CreateAndWireParser();
        _pane.InitializeSessionCore("scripted", string.Empty, profile: null, cols: 80, rows: 24);
        PumpUntil(() => attached == 1, "PersistentSessionAttached fired");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, attached);
    }

    [AvaloniaFact]
    public void A_failed_attach_shows_its_banner_stops_input_and_Enter_reconnects()
    {
        // The daemon loses the session between CreatePersistent and the pane's attach, so the attach
        // gets an error reply over a connection that stays up: the session reports connected, not
        // faulted, still running - ShouldReconnectOnEnter alone would say no.
        var factory = new AfterFirstCreateFactory(_factory, () => _mux.Server.KillAllSessions());
        _pane = new TerminalPane();
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = factory;
        int exited = 0;
        _pane.ProcessExited += (_, _) => exited++;
        var notices = RecordNotices();
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains("[Multiplexer attach failed"), "the attach-failed banner is shown");
        Assert.Empty(notices); // a failed attach shows its banner, not the lost notice

        var failed = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.True(failed.IsConnected);
        Assert.False(failed.IsFaulted);
        Assert.True(failed.IsProcessRunning);
        Assert.False(failed.IsAttached);
        Assert.False(TerminalPane.ShouldReconnectOnEnter(failed));
        Assert.Equal(0, exited);
        Assert.Null(_pane.TermView.SessionForTest); // keystrokes, text and mouse no longer reach it

        PressEnter();
        var fresh = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.NotEqual(failed.Id, fresh.Id);
        PumpUntil(() => fresh.IsAttached, "the fresh session attached");
        PumpUntil(() => notices.Count == 1, "the lost notice is raised");
        Assert.Equal(TerminalPane.MuxPreviousLostBanner, notices.Single().Message);
        Assert.Same(fresh, _pane.TermView.SessionForTest);
        Assert.Equal(0, exited);
    }

    [AvaloniaFact]
    public void Enter_on_a_faulted_session_kills_it_and_starts_a_fresh_one()
    {
        MuxClientSession s = StartHostedPane();
        Guid old = s.Id;
        HeadlessTerminalSession m = _mux.Mux(old);
        ScriptedTerminalSession child = _mux.Fake(old);
        Task.Run(() => m.MakeParserThrowOnReplyAsync()).GetAwaiter().GetResult();
        child.Emit("\x1b[c"); // DA1: the reply throws inside the daemon's parser, which faults the session
        // PR #489 review 2, item 7: its own wording - Enter does not "reconnect" to it, it ends it.
        PumpUntil(() => BufferText(_pane!.Buffer!).Contains(TerminalPane.MuxSessionFailedBanner), "the session-failed banner is shown");
        Assert.DoesNotContain("[Multiplexer disconnected]", BufferText(_pane!.Buffer!));
        Assert.True(s.IsFaulted);
        Assert.True(s.IsConnected);
        var notices = RecordNotices();

        PressEnter();
        var fresh = Assert.IsType<MuxClientSession>(_pane!.Session);
        Assert.NotEqual(old, fresh.Id);
        PumpUntil(() => fresh.IsAttached, "the fresh session attached");
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(notices); // a deliberate new shell, not a "previous session lost"
        PumpUntil(() => child.Disposed, "the faulted session's child was killed");
        PumpUntil(() => { _mux.Server.ReapExitedSessions(TimeSpan.Zero); return !_mux.Server.GetSessionIds().Contains(old); },
            "the killed session left the daemon");
    }

    /// <summary>
    /// PR #489 review 2, item 4: a restored pane whose daemon is slow or down used to get a fresh
    /// non-persistent local shell and forget its id - the user's shell kept running in the daemon,
    /// unreachable. Now: no local shell, a retry banner, the id kept; Enter reattaches once the
    /// daemon answers.
    /// </summary>
    [AvaloniaFact]
    public void An_unreachable_daemon_on_restore_keeps_the_id_and_Enter_reattaches_it()
    {
        Guid id;
        using (MuxClient seed = Task.Run(() => MuxClient.ConnectAsync(_mux.Listener.Connect(), null, CancellationToken.None)).GetAwaiter().GetResult())
        {
            id = Task.Run(() => MuxTestHost.SpawnAsync(seed)).GetAwaiter().GetResult();
        }

        _mux.Fake(id).Emit("still running in the daemon\r\n");
        bool reachable = false;
        var fallback = new RecordingSessionFactory(new FakeTerminalSession());
        using var gatedHost = new MuxConnectionHost(
            ct => Volatile.Read(ref reachable)
                ? MuxClient.ConnectAsync(_mux.Listener.Connect(), null, ct)
                : throw new MuxUnavailableException("daemon not ready"),
            "test", null)
        { FailureCooldown = TimeSpan.Zero };
        var factory = new MuxTerminalSessionFactory(gatedHost, fallback, null) { ConnectTimeout = TimeSpan.FromSeconds(2) };

        // "scripted": the same program MuxTestHost.SpawnAsync seeded above, or the new
        // command-match check (correctly) refuses to reattach to it.
        _pane = new TerminalPane("scripted") { MuxSessionIdToRestore = id };
        PaneSpawnTestHelpers.DisableShellIntegration(_pane);
        _pane.SessionFactory = factory;
        var notices = RecordNotices();
        _window = new Avalonia.Controls.Window { Content = _pane, Width = 900, Height = 500 };
        _window.Show();
        PumpUntil(() => BufferText(_pane.Buffer!).Contains(TerminalPane.MuxUnreachableBanner), "the not-reachable banner is shown");

        Assert.Null(_pane.Session);                     // no stand-in local shell
        Assert.Null(fallback.LastRequest);
        Assert.Equal(id, _pane.MuxSessionIdToRestore);  // kept: saved with the session, retried on Enter
        Assert.Empty(notices);                          // not the "will not persist" toast
        Assert.Equal(id.ToString("D"), Ntilde.Shell.SessionManager.BuildPaneTree(_pane)!.MuxSessionId);

        PressEnter(); // still unreachable: the banner again, the id still kept
        Assert.Null(_pane.Session);
        Assert.Equal(id, _pane.MuxSessionIdToRestore);

        Volatile.Write(ref reachable, true);
        PressEnter();
        var again = Assert.IsType<MuxClientSession>(_pane.Session);
        Assert.Equal(id, again.Id);
        PumpUntil(() => again.IsAttached, "reattached");
        PumpUntil(() => BufferText(_pane.Buffer!).Contains("still running in the daemon"), "the reattach snapshot shows the daemon's screen");
        Assert.Null(fallback.LastRequest);
        Assert.Empty(notices);
    }

    /// <summary>Delegates to a real factory and runs an action right after the first CreatePersistent.</summary>
    private sealed class AfterFirstCreateFactory(IPersistentSessionFactory inner, Action afterFirstCreate) : IPersistentSessionFactory
    {
        private int _calls;

        public ITerminalSession Create(TerminalSessionRequest request) => CreatePersistent(request).Session!;

        public PersistentSessionResult CreatePersistent(TerminalSessionRequest request)
        {
            PersistentSessionResult result = inner.CreatePersistent(request);
            if (Interlocked.Increment(ref _calls) == 1) afterFirstCreate();
            return result;
        }
    }

    /// <summary>Records the current pane's PersistenceNotice events (raised on the UI thread).</summary>
    private System.Collections.Generic.List<(string Title, string Message)> RecordNotices()
    {
        var notices = new System.Collections.Generic.List<(string Title, string Message)>();
        _pane!.PersistenceNotice += (_, title, message, _) => notices.Add((title, message));
        return notices;
    }

    private static string BufferText(TerminalBuffer buffer) => MuxTestText.VisibleText(buffer);
}
