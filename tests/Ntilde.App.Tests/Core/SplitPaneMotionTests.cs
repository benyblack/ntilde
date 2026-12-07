using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Ntilde.Controls;
using Ntilde.Tests.Infra;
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
        bool expanded = false;
        clip.PropertyChanged += (_, e) =>
        {
            if (e.Property != RectangleGeometry.RectProperty) return;
            initialReveal ??= clip.Rect;
            if (divider.RenderTransform is TranslateTransform offset)
            {
                initialDividerOffset ??= new Point(offset.X, offset.Y);
                dividerStayedAligned &= offset.X == clip.Rect.X && offset.Y == clip.Rect.Y;
            }
            expanded |= clip.Rect.Width > 0 && clip.Rect.Height > 0;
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

        await revealed.Task.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.True(expanded);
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
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Assert.True(await close);
        var overlay = Assert.Single(layer.Children);
        Assert.False(overlay.IsHitTestVisible);
        Assert.Same(surviving, tab.Content);
        Assert.Null(closing.Session);

        var animationComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        overlay.DetachedFromVisualTree += (_, _) => animationComplete.TrySetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.Same(surviving.ActiveControl, window.FocusManager!.GetFocusedElement());

        await animationComplete.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Empty(layer.Children);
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

    private static (MainWindow Window, TabItem Tab, TerminalPane Pane) OpenWindow()
    {
        var window = TestMainWindowFactory.Create();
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
}
