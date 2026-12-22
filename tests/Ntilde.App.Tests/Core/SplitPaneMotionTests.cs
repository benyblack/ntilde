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
using Ntilde.Rendering;
using Ntilde.Shell;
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

    [AvaloniaFact]
    public async Task The_closing_frame_shows_what_the_terminal_showed()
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
        session.EmitOutput("\u001b[H\u001b[48;2;255;0;255m" + new string(' ', 200)); // wraps over the first rows, whatever the width
        Dispatcher.UIThread.RunJobs();
        window.ShouldReduceMotion = static () => false;

        Assert.True(await (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", window.AllPanesForTest()[^1], true)!);

        var overlay = Assert.Single(window.FindControl<Canvas>("PaneCloseLayer")!.Children);
        var size = new Size(overlay.Width, overlay.Height);
        overlay.Measure(size);
        overlay.Arrange(new Rect(size));
        using var target = new RenderTargetBitmap(PixelSize.FromSize(size, 1));
        target.Render(overlay);
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        using var pixels = SKBitmap.Decode(stream.ToArray());
        Assert.Contains(SKColors.Magenta, pixels.Pixels);
    }

    /// <summary>The live view holds an update the program has not finished (<c>CSI ? 2026 h</c>); the closing frame must not show it.</summary>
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
        session.EmitOutput("\u001b[?2026hhalf an update" + (updateFinished ? "\u001b[?2026l" : ""));
        Dispatcher.UIThread.RunJobs();
        var closing = window.AllPanesForTest()[^1];
        Assert.Equal(!updateFinished, closing.Buffer!.IsSynchronizedOutput);
        using (var target = new RenderTargetBitmap(PixelSize.FromSize(closing.Bounds.Size, 1)))
        {
            Assert.Equal(updateFinished, closing.RenderClosingFrame(target));
            Assert.Equal(updateFinished, closing.TermView.LastOffscreenGlyphEntriesForTest > 0); // a picture nobody uses is not drawn
        }
        window.ShouldReduceMotion = static () => false;

        Assert.True(await (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", closing, true)!);

        Assert.Equal(updateFinished ? 1 : 0, window.FindControl<Canvas>("PaneCloseLayer")!.Children.Count);
        Assert.Single(window.AllPanesForTest());
    }

    /// <summary>The parser holds the buffer while it works, and that can include decoding an inline image.</summary>
    [AvaloniaFact]
    public async Task A_closing_frame_gives_up_on_a_busy_buffer()
    {
        var (window, _, pane) = OpenSplit();
        using var target = new RenderTargetBitmap(PixelSize.FromSize(pane.Bounds.Size, 1));
        var gate = pane.Buffer!.Lock;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = Task.Factory.StartNew(() =>
        {
            gate.EnterWriteLock();
            try
            {
                held.Set();
                return release.Wait(TimeSpan.FromSeconds(30)); // lets go by itself, so a draw that waits fails and does not hang
            }
            finally { gate.ExitWriteLock(); }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(held.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        bool drawn = pane.RenderClosingFrame(target);
        release.Set();

        Assert.True(await writer, "The closing frame waited for the writer.");
        Assert.False(drawn);
        Assert.True(pane.RenderClosingFrame(target)); // and the next one, on an idle buffer, is drawn
        GC.KeepAlive(window);
    }

    /// <summary>Decoding is unbounded work on the UI thread, and the closing frame is only decoration.</summary>
    [AvaloniaFact]
    public void The_closing_frame_decodes_no_images()
    {
        var (window, _, pane) = OpenSplit();
        var parser = new AnsiParser(pane.Buffer!)
        {
            ImageDecoder = new SkiaImageDecoder { DeferSixelDecoding = true },
            CellWidth = 10,
            CellHeight = 20,
        };
        parser.Process("\u001b[H\u001bPq#1;2;100;0;0#1!30~\u001b\\\u001b[5;1H\u001bPq#1;2;0;0;100#1!30~\u001b\\");
        var images = pane.Buffer!.Images.Select(image => Assert.IsType<NativeSixelImage>(image.ImageHandle)).ToArray();
        Assert.Equal(2, images.Length);
        using var target = new RenderTargetBitmap(PixelSize.FromSize(pane.Bounds.Size, 1));

        Assert.True(pane.RenderClosingFrame(target));
        Assert.All(images, image => Assert.False(image.IsMaterialized));

        pane.TermView.RenderOffscreen(target); // an export still decodes every image it shows
        Assert.All(images, image => Assert.True(image.IsMaterialized));
        GC.KeepAlive(window);
    }

    /// <summary>Two shells exiting together, or an agent closing two panes: a close in flight refuses the next one.</summary>
    [AvaloniaFact]
    public async Task Panes_of_a_split_can_close_back_to_back_with_motion()
    {
        var (window, left, middle) = OpenSplit();
        window.PressShortcut("split_vertical", "Ctrl+Shift+D");
        Dispatcher.UIThread.RunJobs();
        var right = Assert.Single(window.AllPanesForTest(), pane => pane != left && pane != middle);
        window.ShouldReduceMotion = static () => false;

        var first = (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", right, true)!;
        var second = (Task<bool>)WindowTestSupport.Invoke(window, "ClosePaneAsync", middle, true)!;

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
