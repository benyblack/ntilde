using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Ntilde.Controls;
using Ntilde.Pty;
using Ntilde.Shell;
using Ntilde.Shell.Theming;
using Ntilde.Tests.Controls;
using Ntilde.Tests.Infra;
using Ntilde.VT;
using SkiaSharp;
using Xunit;

namespace Ntilde.Tests.Core;

public sealed class SplitPaneMotionTests : IDisposable, IClassFixture<TestAppDataRoot>
{
    public void Dispose() => TestMainWindowFactory.DisposeCreatedWindows();

    [AvaloniaFact]
    public void Split_focus_pulses_after_keyboard_focus_and_keeps_its_border_with_reduced_motion()
    {
        var (window, left, right) = OpenSplit();
        var leftPulse = Pulse(left);
        bool leftBrightened = false;
        leftPulse.PropertyChanged += (_, e) => leftBrightened |= e.Property == Visual.OpacityProperty && leftPulse.Opacity > 0;
        var rightPulse = Pulse(right);
        bool rightBrightened = false;
        rightPulse.PropertyChanged += (_, e) => rightBrightened |= e.Property == Visual.OpacityProperty && rightPulse.Opacity > 0;

        window.ShouldReduceMotion = () =>
        {
            Assert.Same(left.ActiveControl, window.FocusManager!.GetFocusedElement());
            return false;
        };
        window.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.Same(left.ActiveControl, window.FocusManager!.GetFocusedElement());
        Assert.True(leftBrightened);
        Assert.True(Indicator(left).IsVisible);
        Assert.False(Indicator(right).IsVisible);

        window.ShouldReduceMotion = static () => false;
        window.PressShortcut("command_palette", "Ctrl+Shift+P");
        leftBrightened = false;
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.Same(left.ActiveControl, window.FocusManager.GetFocusedElement());
        Assert.False(leftBrightened);

        bool readPreference = false;
        window.ShouldReduceMotion = () =>
        {
            readPreference = true;
            Assert.Same(right.ActiveControl, window.FocusManager.GetFocusedElement());
            return true;
        };
        var point = right.ActiveControl.TranslatePoint(new Point(18, 30), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.True(readPreference);
        Assert.Same(right.ActiveControl, window.FocusManager.GetFocusedElement());
        Assert.True(Indicator(right).IsVisible);
        Assert.False(Indicator(left).IsVisible);
        Assert.Equal(0d, rightPulse.Opacity);
        Assert.False(rightBrightened);
    }

    [AvaloniaFact]
    public void Zoom_hides_the_split_border_and_unzoom_restores_it()
    {
        var (window, left, right) = OpenSplit();
        Assert.True(Indicator(right).IsVisible);
        Assert.False(Indicator(left).IsVisible);

        window.PressShortcut("toggle_pane_zoom", "Ctrl+Shift+Z");
        Dispatcher.UIThread.RunJobs();

        Assert.Same(right.ActiveControl, window.FocusManager!.GetFocusedElement());
        Assert.False(Indicator(right).IsVisible);

        window.PressShortcut("toggle_pane_zoom", "Ctrl+Shift+Z");
        Dispatcher.UIThread.RunJobs();

        Assert.Same(right.ActiveControl, window.FocusManager.GetFocusedElement());
        Assert.True(Indicator(right).IsVisible);
        Assert.False(Indicator(left).IsVisible);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pane_zoom_and_restore_keep_focus_and_honor_reduced_motion(bool reduceMotion)
    {
        var (window, _, pane) = OpenSplit();
        window.ShouldReduceMotion = () => reduceMotion;
        var before = pane.Bounds.Size;

        await ToggleAndCheckAsync();
        Assert.True(pane.Bounds.Width > before.Width);
        await ToggleAndCheckAsync();
        Assert.Equal(before, pane.Bounds.Size);

        async Task ToggleAndCheckAsync()
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == Visual.RenderTransformProperty && pane.RenderTransform == null) finished.TrySetResult();
            }

            pane.PropertyChanged += OnChanged;
            try
            {
                window.PressShortcut("toggle_pane_zoom", "Ctrl+Shift+Z");
                Dispatcher.UIThread.RunJobs();
                Assert.Same(pane.ActiveControl, window.FocusManager!.GetFocusedElement());
                if (reduceMotion)
                    Assert.Null(pane.RenderTransform);
                else
                    await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(0, pane.ZIndex);
            }
            finally
            {
                pane.PropertyChanged -= OnChanged;
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(Orientation.Horizontal)]
    [InlineData(Orientation.Vertical)]
    public async Task The_divider_moves_with_the_reveal_without_resizing_the_new_pane(Orientation orientation)
    {
        var (window, tab, original) = OpenWindow();
        window.ShouldReduceMotion = static () => false;
        WindowTestSupport.Invoke(window, "SplitPane", orientation);

        var pane = NewPane(tab, original);
        var divider = Assert.Single(Assert.IsType<Grid>(tab.Content).Children.OfType<GridSplitter>());
        var clip = Assert.IsType<RectangleGeometry>(pane.Clip);
        Rect? initialReveal = null;
        Point? initialDividerOffset = null;
        bool dividerStayedAligned = true;
        clip.PropertyChanged += (_, e) =>
        {
            if (e.Property != RectangleGeometry.RectProperty) return;
            initialReveal ??= clip.Rect;
            if (divider.RenderTransform is TranslateTransform offset)
            {
                initialDividerOffset ??= new Point(offset.X, offset.Y);
                dividerStayedAligned &= offset.X == clip.Rect.X && offset.Y == clip.Rect.Y;
            }
        };
        var revealed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pane.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.ClipProperty && pane.Clip == null)
            {
                revealed.TrySetResult();
            }
        };
        Dispatcher.UIThread.RunJobs();

        Assert.Same(pane.ActiveControl, window.FocusManager!.GetFocusedElement());
        var settledSize = pane.Bounds.Size;
        Assert.Equal(orientation == Orientation.Horizontal
            ? new Rect(settledSize.Width, 0, 0, settledSize.Height)
            : new Rect(0, settledSize.Height, settledSize.Width, 0), initialReveal);
        Assert.Equal(initialReveal!.Value.Position, initialDividerOffset);

        await revealed.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(new Rect(settledSize), clip.Rect);
        Assert.True(dividerStayedAligned);
        Assert.Null(pane.Clip);
        Assert.Null(divider.RenderTransform);
        Assert.Equal(settledSize, pane.Bounds.Size);
    }

    [AvaloniaFact]
    public void Zoom_cancels_the_reveal_of_a_new_split()
    {
        var (window, tab, original) = OpenWindow();
        window.ShouldReduceMotion = static () => false;
        WindowTestSupport.Invoke(window, "SplitPane", Orientation.Horizontal);
        var pane = NewPane(tab, original);
        var divider = Assert.Single(Assert.IsType<Grid>(tab.Content).Children.OfType<GridSplitter>());
        Assert.NotNull(pane.Clip);

        Assert.True((bool)WindowTestSupport.Invoke(window, "EnterPaneZoom", tab, pane, false)!);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(pane, tab.Content);
        Assert.Same(pane.ActiveControl, window.FocusManager!.GetFocusedElement());
        Assert.Null(pane.Clip);
        Assert.Null(divider.RenderTransform);
    }

    [AvaloniaTheory]
    [InlineData(Orientation.Horizontal, true)]
    [InlineData(Orientation.Vertical, false)]
    public async Task Split_close_promotes_the_survivor_while_the_old_frame_shrinks(
        Orientation orientation, bool closeOriginal)
    {
        var (window, tab, original) = OpenWindow();
        window.ShouldReduceMotion = static () => true;
        WindowTestSupport.Invoke(window, "SplitPane", orientation);
        Dispatcher.UIThread.RunJobs();
        using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);

        var newPane = NewPane(tab, original);
        var closing = closeOriginal ? original : newPane;
        var surviving = closeOriginal ? newPane : original;
        var layer = window.FindControl<Canvas>("PaneCloseLayer")!;
        window.ShouldReduceMotion = static () => false;

        var close = (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", closing, true)!;
        Assert.True(close.IsCompletedSuccessfully); // the frame is decoration: the close never waits for it
        Assert.True(await close);
        var overlay = Assert.Single(layer.Children);
        Assert.False(overlay.IsHitTestVisible);
        Assert.Same(surviving, tab.Content);
        Assert.Null(closing.Session);

        var animationComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        overlay.DetachedFromVisualTree += (_, _) => animationComplete.TrySetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.Same(surviving.ActiveControl, window.FocusManager!.GetFocusedElement());

        await animationComplete.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(layer.Children);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_closing_frame_is_a_plain_block_in_the_background_the_pane_shows(bool reverseVideo)
    {
        var (window, _, right) = OpenSplit();
        var magenta = TermColor.FromArgb(64, 255, 0, 255); // the terminal draws a theme background without its alpha
        right.Buffer!.Theme = reverseVideo ? new TerminalTheme { Foreground = magenta } : new TerminalTheme { Background = magenta };
        right.Buffer.SetReverseVideo(reverseVideo);
        Assert.True(right.IsActivePane);
        window.ShouldReduceMotion = static () => false;

        Assert.True(await (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", right, true)!);

        Assert.Equal(SKColors.Magenta, ClosingFrameColor(window));
    }

    [AvaloniaFact]
    public async Task The_closing_frame_of_an_inactive_pane_keeps_its_dimming()
    {
        var (window, left, right) = OpenSplit();
        left.Buffer!.Theme = new TerminalTheme { Background = TermColor.White };
        left.Resources[ThemeKeys.PaneDim] = new SolidColorBrush(Color.FromArgb(128, 0, 0, 0)); // a profile theme has its own
        Assert.True(right.IsActivePane);
        window.ShouldReduceMotion = static () => false;

        Assert.True(await (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", left, true)!);

        Assert.InRange(ClosingFrameColor(window).Red, 126, 128); // half black over white
    }

    /// <summary>The screen does not show a color from an update the program has not finished (<c>CSI ? 2026 h</c>).</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pane_closed_during_synchronized_output_has_no_closing_frame(bool updateFinished)
    {
        var session = new FakeTerminalSession();
        var window = TestMainWindowFactory.Create(AppServices.BuildForDesigner() with
        {
            SessionFactory = new RecordingSessionFactory(session),
        });
        window.ShouldReduceMotion = static () => true;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.PressShortcut("split_vertical", "Ctrl+Shift+D");
        Dispatcher.UIThread.RunJobs();
        var closing = window.AllPanesForTest()[^1];
        window.ShouldReduceMotion = static () => false;
        // No dispatcher work from here to the close: it could run the timer that ends an abandoned update.
        session.EmitOutput("\u001b[?2026h\u001b]11;#ff00ff\u0007" + (updateFinished ? "\u001b[?2026l" : ""));
        Assert.Equal(!updateFinished, closing.Buffer!.IsSynchronizedOutput);
        Assert.Equal(TermColor.Magenta, closing.Buffer.PresentedDefaultBackground);

        Assert.True(await (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", closing, true)!);

        Assert.Equal(updateFinished ? 1 : 0, window.FindControl<Canvas>("PaneCloseLayer")!.Children.Count);
    }

    [AvaloniaFact]
    public async Task A_closing_frame_does_not_wait_for_a_busy_terminal()
    {
        var (window, _, right) = OpenSplit();
        var tab = window.FindControl<TabControl>("Tabs")!.SelectedItem!;
        window.ShouldReduceMotion = static () => false;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            right.Buffer!.Lock.EnterWriteLock();
            try
            {
                held.Set();
                return release.Wait(TimeSpan.FromSeconds(30));
            }
            finally { right.Buffer.Lock.ExitWriteLock(); }
        });
        Assert.True(held.Wait(TimeSpan.FromSeconds(30)));

        object? whileBusy = WindowTestSupport.Invoke(window, "GetClosingSplitFrame", right, tab);
        release.Set();

        Assert.True(await writer); // the frame came back while the writer still held the terminal
        Assert.Null(whileBusy);
        Assert.NotNull(WindowTestSupport.Invoke(window, "GetClosingSplitFrame", right, tab));
    }

    /// <summary>Leaving zoom and moving a pane animate it with a transform, away from where it was laid out.</summary>
    [AvaloniaFact]
    public void A_pane_that_is_still_moving_has_no_closing_frame()
    {
        var (window, _, right) = OpenSplit();
        var tab = window.FindControl<TabControl>("Tabs")!.SelectedItem!;
        window.ShouldReduceMotion = static () => false;

        right.RenderTransform = new TranslateTransform(-100, 0);
        Assert.Null(WindowTestSupport.Invoke(window, "GetClosingSplitFrame", right, tab));

        right.RenderTransform = null;
        Assert.NotNull(WindowTestSupport.Invoke(window, "GetClosingSplitFrame", right, tab));
    }

    private static SKColor ClosingFrameColor(MainWindow window)
    {
        var overlay = Assert.Single(window.FindControl<Canvas>("PaneCloseLayer")!.Children);
        var size = new Size(overlay.Width, overlay.Height);
        overlay.Measure(size);
        overlay.Arrange(new Rect(size));
        using var target = new RenderTargetBitmap(PixelSize.FromSize(size, 1));
        target.Render(overlay);
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        using var pixels = SKBitmap.Decode(stream.ToArray());
        return pixels.GetPixel(pixels.Width / 2, pixels.Height / 2);
    }

    /// <summary>Two shells exiting together, or an agent closing two panes: a close in flight refuses the next one.</summary>
    [AvaloniaFact]
    public async Task Panes_of_a_split_can_close_back_to_back_with_motion()
    {
        var (window, left, middle) = OpenSplit();
        window.PressShortcut("split_vertical", "Ctrl+Shift+D");
        Dispatcher.UIThread.RunJobs();
        var right = Assert.Single(window.AllPanesForTest(), pane => pane != left && pane != middle);
        var layer = window.FindControl<Canvas>("PaneCloseLayer")!;
        double leftPaneEnd = left.TranslatePoint(new Point(left.Bounds.Width, 0), layer)!.Value.X;
        window.ShouldReduceMotion = static () => false;

        var first = (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", right, true)!;
        Assert.Single(layer.Children);
        var second = (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", middle, true)!;

        // The first close moved the middle pane, and nothing has laid it out there yet: no frame over the pane that stays.
        Assert.All(layer.Children, frame => Assert.True(Canvas.GetLeft(frame) >= leftPaneEnd));
        Assert.True(await first);
        Assert.True(await second);
        Assert.Same(left, Assert.Single(window.AllPanesForTest()));
        Assert.Null(right.Session);
        Assert.Null(middle.Session);
    }

    [AvaloniaFact]
    public async Task Split_close_with_reduced_motion_promotes_without_an_overlay()
    {
        var (window, left, right) = OpenSplit();
        var layer = window.FindControl<Canvas>("PaneCloseLayer")!;

        var close = (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", right, true)!;
        Assert.True(close.IsCompletedSuccessfully);
        Assert.True(await close);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(left.ActiveControl, window.FocusManager!.GetFocusedElement());
        Assert.Null(right.Session);
        Assert.Empty(layer.Children);
    }

    private static (MainWindow Window, TerminalPane Left, TerminalPane Right) OpenSplit()
    {
        var (window, tab, left) = OpenWindow();
        window.ShouldReduceMotion = static () => true;
        Assert.False(Indicator(left).IsVisible);

        window.PressShortcut("split_vertical", "Ctrl+Shift+D");
        Dispatcher.UIThread.RunJobs();

        var right = NewPane(tab, left);
        Assert.Same(right.ActiveControl, window.FocusManager!.GetFocusedElement());
        Assert.Null(right.Clip);
        Assert.Null(Assert.Single(Assert.IsType<Grid>(tab.Content).Children.OfType<GridSplitter>()).RenderTransform);
        return (window, left, right);
    }

    /// <summary>Not real shells: their startup output keeps a terminal busy at times, and a closing frame does not wait.</summary>
    private sealed class QuietSessionFactory : ITerminalSessionFactory
    {
        public ITerminalSession Create(TerminalSessionRequest request) => new FakeTerminalSession();
    }

    private static (MainWindow Window, TabItem Tab, TerminalPane Pane) OpenWindow()
    {
        var window = TestMainWindowFactory.Create(AppServices.BuildForDesigner() with
        {
            SessionFactory = new QuietSessionFactory(),
        });
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var tabs = window.FindControl<TabControl>("Tabs")!;
        var tab = Assert.IsType<TabItem>(tabs.SelectedItem);
        return (window, tab, Assert.IsType<TerminalPane>(tab.Content));
    }

    private static TerminalPane NewPane(TabItem tab, TerminalPane original)
    {
        var split = Assert.IsType<Grid>(tab.Content);
        return Assert.Single(split.Children.OfType<TerminalPane>(), pane => pane != original);
    }

    private static Grid Indicator(TerminalPane pane) => pane.FindControl<Grid>("FocusBorder")!;

    private static Border Pulse(TerminalPane pane) => pane.FindControl<Border>("FocusPulse")!;

    [AvaloniaFact]
    public void The_command_palette_moves_the_active_pane()
    {
        var (window, left, right) = OpenSplit();
        window.PressShortcut("command_palette", "Ctrl+Shift+P");
        var search = window.FindControl<TextBox>("CommandSearchBox")!;
        search.Text = "Pane: Move Left";
        Dispatcher.UIThread.RunJobs();

        var command = Assert.IsType<Ntilde.Shell.TerminalCommand>(window.FindControl<ListBox>("CommandList")!.SelectedItem);
        Assert.Equal("move_pane_left", command.Id);
        search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Enter });
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, Grid.GetColumn(right));
        Assert.Equal(2, Grid.GetColumn(left));
        Assert.Same(right.ActiveControl, window.FocusManager!.GetFocusedElement());
    }

    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Moving_a_pane_preserves_sessions_and_focus(bool reduceMotion, bool nested)
    {
        var (window, left, right) = OpenSplit();
        var source = right;
        if (nested)
        {
            var tab = Assert.IsType<TabItem>(window.FindControl<TabControl>("Tabs")!.SelectedItem);
            WindowTestSupport.Invoke(window, "SplitPane", Orientation.Vertical);
            Dispatcher.UIThread.RunJobs();
            source = Assert.Single(window.AllPanesForTest(), pane => pane != left && pane != right);
            Assert.NotNull(tab.Content);
        }

        window.ShouldReduceMotion = () => reduceMotion;
        var sourceGrid = Assert.IsType<Grid>(source.Parent);
        var targetGrid = Assert.IsType<Grid>(left.Parent);
        var sourceSlot = (Grid.GetRow(source), Grid.GetColumn(source));
        var targetSlot = (Grid.GetRow(left), Grid.GetColumn(left));
        var sourceSession = source.Session;
        var targetSession = left.Session;
        var layer = window.FindControl<Canvas>("PaneCloseLayer")!;
        var method = typeof(MainWindow).GetMethod("MovePaneAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var direction = Enum.Parse(method.GetParameters()[0].ParameterType, "Left");
        var move = Assert.IsAssignableFrom<Task>(method.Invoke(window, [direction]));

        if (reduceMotion)
            Assert.Empty(layer.Children);
        else
        {
            var cue = Assert.Single(layer.Children);
            Assert.Equal("PaneMovePreview", cue.Name);
            Assert.False(cue.IsHitTestVisible);
            Assert.Equal(sourceSlot, (Grid.GetRow(source), Grid.GetColumn(source)));
        }

        await move.WaitAsync(TimeSpan.FromSeconds(15));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(layer.Children);
        Assert.Same(targetGrid, source.Parent);
        Assert.Same(sourceGrid, left.Parent);
        Assert.Equal(targetSlot, (Grid.GetRow(source), Grid.GetColumn(source)));
        Assert.Equal(sourceSlot, (Grid.GetRow(left), Grid.GetColumn(left)));
        Assert.Same(sourceSession, source.Session);
        Assert.Same(targetSession, left.Session);
        Assert.Same(source.ActiveControl, window.FocusManager!.GetFocusedElement());
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Broadcast_highlights_the_split_and_keeps_a_steady_outline(bool reduceMotion)
    {
        var (window, left, right) = OpenSplit();
        window.ShouldReduceMotion = () => reduceMotion;
        var statusBar = left.FindControl<Border>("StatusBar")!;
        statusBar.IsVisible = true;
        window.PressShortcut("toggle_broadcast_input", "Ctrl+Shift+B");
        window.UpdateLayout();

        var leftOutline = left.FindControl<Panel>("BroadcastTargetOutline")!;
        Assert.Same(statusBar.Parent, leftOutline.Parent);
        Assert.True(statusBar.Bounds.Intersects(leftOutline.Bounds));
        Assert.True(leftOutline.ZIndex > statusBar.ZIndex);

        foreach (var pane in new[] { left, right })
        {
            var outline = pane.FindControl<Panel>("BroadcastTargetOutline")!;
            var pulse = pane.FindControl<Border>("BroadcastPulse")!;
            Assert.True(outline.IsVisible);
            Assert.False(outline.IsHitTestVisible);
            Assert.Equal(!reduceMotion, pulse.Classes.Contains("animate-broadcast"));
        }

        window.ShouldReduceMotion = static () => true;
        window.PressShortcut("toggle_pane_zoom", "Ctrl+Shift+Z");
        Assert.False(right.FindControl<Panel>("BroadcastTargetOutline")!.IsVisible);
        window.PressShortcut("toggle_pane_zoom", "Ctrl+Shift+Z");
        Assert.True(right.FindControl<Panel>("BroadcastTargetOutline")!.IsVisible);
        Assert.DoesNotContain("animate-broadcast", right.FindControl<Border>("BroadcastPulse")!.Classes);
        window.PressShortcut("toggle_broadcast_input", "Ctrl+Shift+B");
        Assert.False(left.FindControl<Panel>("BroadcastTargetOutline")!.IsVisible);
        Assert.False(right.FindControl<Panel>("BroadcastTargetOutline")!.IsVisible);
    }
}
