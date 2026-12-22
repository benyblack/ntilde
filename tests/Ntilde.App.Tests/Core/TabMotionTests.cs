using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ntilde.Controls;
using Ntilde.Shell;
using Ntilde.Tests.Infra;
using SkiaSharp;
using Xunit;

namespace Ntilde.Tests.Core;

public sealed class TabMotionTests : IDisposable, IClassFixture<TestAppDataRoot>
{
    public void Dispose() => TestMainWindowFactory.DisposeCreatedWindows();

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opening_slides_the_header_while_the_new_terminal_gets_focus(bool vertical)
    {
        var (window, tabs, _) = OpenWindow(vertical);
        window.ShouldReduceMotion = static () => false;
        Vector? startingOffset = null;
        double? startingOpacity = null;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tabs.Items.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not { Count: 1 } || e.NewItems[0] is not TabItem added) return;

            added.PropertyChanged += (_, change) =>
            {
                if (change.Property == Visual.OpacityProperty && startingOpacity == null &&
                    added.RenderTransform is TranslateTransform offset)
                {
                    startingOffset = new Vector(offset.X, offset.Y);
                    startingOpacity = added.Opacity;
                }

                if (change.Property == Visual.RenderTransformProperty && added.RenderTransform == null)
                    settled.TrySetResult();
            };
        };

        window.PressShortcut("new_tab", "Ctrl+Shift+T");

        var tab = Assert.IsType<TabItem>(tabs.SelectedItem);
        var pane = Assert.IsType<TerminalPane>(tab.Content);
        var offset = Assert.IsType<Vector>(startingOffset);
        Assert.Equal(vertical, offset.Y > 0);
        Assert.Equal(!vertical, offset.X > 0);
        Assert.InRange(Assert.IsType<double>(startingOpacity), 0.01, 0.99);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(pane.ActiveControl, window.FocusManager!.GetFocusedElement());
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(tab.RenderTransform);
        Assert.Equal(1d, tab.Opacity);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_removes_the_tab_and_moves_its_neighbor_into_the_gap(bool vertical)
    {
        var (window, tabs, layer) = OpenWindow(vertical);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var closing = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var neighbor = Assert.IsType<TabItem>(tabs.SelectedItem);
        tabs.SelectedItem = closing;
        Dispatcher.UIThread.RunJobs();
        using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
        window.ShouldReduceMotion = static () => false;

        Assert.True(await CloseTabAsync(window, closing));

        Assert.DoesNotContain(closing, tabs.Items);
        Assert.Null(closing.Content);
        var selectedPane = Assert.IsType<TerminalPane>(tabs.SelectedContent);
        var snapshot = Assert.Single(layer.Children);
        Assert.False(snapshot.IsHitTestVisible);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        snapshot.DetachedFromVisualTree += (_, _) => settled.TrySetResult();
        Vector? startingOffset = null;
        neighbor.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.RenderTransformProperty && neighbor.RenderTransform is TranslateTransform offset)
                startingOffset ??= new Vector(offset.X, offset.Y);
        };
        Dispatcher.UIThread.RunJobs();

        var offset = Assert.IsType<Vector>(startingOffset);
        Assert.Equal(vertical, offset.Y > 0);
        Assert.Equal(!vertical, offset.X > 0);
        Assert.Same(selectedPane.ActiveControl, window.FocusManager!.GetFocusedElement());

        await settled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(layer.Children);
        Assert.Null(neighbor.RenderTransform);
    }

    /// <summary>
    /// Avalonia completes an animation when its control leaves the tree, so stopping a running exit by taking its header
    /// out ran the exit's own cleanup inside the stop. The stop threw, and the next close left a dead tab behind.
    /// </summary>
    [AvaloniaFact]
    public async Task Closing_another_tab_interrupts_a_running_close_animation()
    {
        var (window, tabs, layer) = OpenWindow(vertical: false);
        var original = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var second = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var third = Assert.IsType<TabItem>(tabs.SelectedItem);
        Dispatcher.UIThread.RunJobs();
        window.ShouldReduceMotion = static () => false;
        var duration = window.TabMotionDuration;
        window.TabMotionDuration = TimeSpan.FromHours(1); // however slow the runner, the second close finds it running

        Assert.True(await CloseTabAsync(window, third));
        var interrupted = RunUntilExitAnimates(layer);
        window.TabMotionDuration = duration;
        Assert.True(await CloseTabAsync(window, second));

        Assert.Same(original, Assert.Single(tabs.Items));
        Assert.DoesNotContain(interrupted, layer.Children);
    }

    [AvaloniaFact]
    public async Task Closing_header_preserves_the_size_and_position_of_artwork_at_double_scale()
    {
        var (window, tabs, layer) = OpenWindow(vertical: false);
        window.SetRenderScaling(2);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var closing = Assert.IsType<TabItem>(tabs.SelectedItem);
        var marker = new Border { Width = 8, Height = 8, Background = Brushes.Magenta };
        var header = new Canvas { Width = 88, Height = 18, Children = { marker } };
        Canvas.SetLeft(marker, 72);
        Canvas.SetTop(marker, 5);
        closing.Header = header;
        Dispatcher.UIThread.RunJobs();
        var origin = marker.TranslatePoint(default, closing)!.Value;

        window.ShouldReduceMotion = static () => false;
        Assert.True(await CloseTabAsync(window, closing));
        var snapshot = Assert.Single(layer.Children);
        var size = new Size(snapshot.Width, snapshot.Height);
        snapshot.Measure(size);
        snapshot.Arrange(new Rect(size));
        using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(size, 2), new Vector(192, 192));
        bitmap.Render(snapshot);
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        using var pixels = SKBitmap.Decode(stream.ToArray());
        var markerCenter = new Point(origin.X + 4, origin.Y + 4);

        Assert.Equal(2, window.RenderScaling);
        Assert.Equal(SKColors.Magenta, pixels.GetPixel((int)(markerCenter.X * 2), (int)(markerCenter.Y * 2)));
        Assert.NotEqual(SKColors.Magenta, pixels.GetPixel((int)((origin.X - 2) * 2), (int)(markerCenter.Y * 2)));
        Assert.NotEqual(SKColors.Magenta, pixels.GetPixel((int)((origin.X + 10) * 2), (int)(markerCenter.Y * 2)));
    }

    [AvaloniaFact]
    public async Task Reduced_motion_opens_and_closes_without_header_effects()
    {
        var (window, tabs, layer) = OpenWindow(vertical: false);
        var original = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        Dispatcher.UIThread.RunJobs();

        var tab = Assert.IsType<TabItem>(tabs.SelectedItem);
        Assert.NotSame(original, tab);
        Assert.Null(tab.RenderTransform);
        Assert.Equal(1d, tab.Opacity);
        Assert.True(await CloseTabAsync(window, tab));
        Dispatcher.UIThread.RunJobs();

        Assert.Same(original, tabs.SelectedItem);
        Assert.Empty(layer.Children);
        Assert.Null(original.RenderTransform);
    }

    [AvaloniaFact]
    public async Task Switching_tabs_crossfades_while_the_destination_receives_keyboard_focus()
    {
        var (window, tabs, _) = OpenWindow(vertical: false);
        var destination = Assert.IsType<TerminalPane>(tabs.SelectedContent);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        Dispatcher.UIThread.RunJobs();
        var previous = Assert.IsType<TerminalPane>(tabs.SelectedContent);
        var outgoing = Assert.IsType<ContentPresenter>(previous.GetVisualParent());
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.DetachedFromVisualTree += (_, _) => settled.TrySetResult();
        bool fadeStartedWithOutgoingVisible = false;
        outgoing.PropertyChanged += (_, e) =>
        {
            if (e.Property == ContentPresenter.IsHitTestVisibleProperty && !outgoing.IsHitTestVisible)
                fadeStartedWithOutgoingVisible = outgoing.IsVisible;
        };
        window.ShouldReduceMotion = static () => false;

        window.PressShortcut("next_tab", "Ctrl+Tab");
        Assert.Same(destination, tabs.SelectedContent);
        Dispatcher.UIThread.RunJobs();

        var incoming = Assert.IsType<ContentPresenter>(destination.GetVisualParent());
        Assert.True(RenderOptions.GetRequiresFullOpacityHandling(incoming.GetVisualParent()!));
        Assert.True(incoming.IsVisible);
        Assert.True(fadeStartedWithOutgoingVisible);
        Assert.Same(destination.ActiveControl, window.FocusManager!.GetFocusedElement());

        await settled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1d, incoming.Opacity);
        Assert.Null(outgoing.Content);
    }

    [AvaloniaFact]
    public void Rapid_and_reduced_motion_switches_leave_only_the_destination_interactive()
    {
        var (window, tabs, _) = OpenWindow(vertical: false);
        var first = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var second = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var third = Assert.IsType<TabItem>(tabs.SelectedItem);
        Dispatcher.UIThread.RunJobs();
        var outgoing = Assert.IsType<ContentPresenter>(Assert.IsType<TerminalPane>(third.Content).GetVisualParent());
        bool interruptedFade = false;
        outgoing.PropertyChanged += (_, e) =>
        {
            if (e.Property != ContentPresenter.IsHitTestVisibleProperty || outgoing.IsHitTestVisible) return;

            // Queue the next input as soon as the fade starts, before another animation tick.
            Dispatcher.UIThread.Post(() =>
            {
                interruptedFade = !outgoing.IsHitTestVisible;
                tabs.SelectedItem = second;
            }, DispatcherPriority.Send);
        };
        window.ShouldReduceMotion = static () => false;
        tabs.SelectedItem = first;
        Dispatcher.UIThread.RunJobs();
        Assert.True(interruptedFade);
        AssertOnlySelectedTerminalIsVisible(second);

        window.ShouldReduceMotion = static () => true;
        window.PressShortcut("prev_tab", "Ctrl+Shift+Tab");
        Dispatcher.UIThread.RunJobs();
        var expected = OperatingSystem.IsMacOS() ? first : third;
        AssertOnlySelectedTerminalIsVisible(expected);

        void AssertOnlySelectedTerminalIsVisible(TabItem selected)
        {
            var pane = Assert.IsType<TerminalPane>(selected.Content);
            Assert.Same(pane, tabs.SelectedContent);
            Assert.Same(pane, Assert.Single(tabs.GetVisualDescendants().OfType<TerminalPane>()));
            var presenter = Assert.IsType<ContentPresenter>(pane.GetVisualParent());
            Assert.True(presenter.IsHitTestVisible);
            Assert.Equal(1d, presenter.Opacity);
            Assert.Same(pane.ActiveControl, window.FocusManager!.GetFocusedElement());
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mac_tab_shortcuts_follow_the_reordered_strip_and_wrap(bool vertical)
    {
        if (!OperatingSystem.IsMacOS()) return;

        var (window, tabs, _) = OpenWindow(vertical);
        var first = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var second = Assert.IsType<TabItem>(tabs.SelectedItem);
        window.PressShortcut("new_tab", "Ctrl+Shift+T");
        var third = Assert.IsType<TabItem>(tabs.SelectedItem);
        Dispatcher.UIThread.RunJobs();
        window.MoveSelectedTab(-1);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(third, tabs.Items[1]);

        window.PressShortcut("next_tab", "Ctrl+Tab");
        Assert.Same(second, tabs.SelectedItem);
        window.PressShortcut("next_tab", "Ctrl+Tab");
        Assert.Same(first, tabs.SelectedItem);
        window.PressShortcut("prev_tab", "Ctrl+Shift+Tab");
        Assert.Same(second, tabs.SelectedItem);
        window.PressShortcut("prev_tab", "Ctrl+Shift+Tab");
        Assert.Same(third, tabs.SelectedItem);
    }

    private static (MainWindow Window, TabControl Tabs, Canvas Layer) OpenWindow(bool vertical)
    {
        var window = TestMainWindowFactory.Create();
        window.ShouldReduceMotion = static () => true;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        if (vertical)
        {
            var settings = (TerminalSettings)typeof(MainWindow)
                .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            settings.TabStripOrientation = "Vertical";
            window.ApplyTabLayout();
            Dispatcher.UIThread.RunJobs();
        }

        var tabs = window.FindControl<TabControl>("Tabs")!;
        var layer = Assert.Single(tabs.GetVisualDescendants().OfType<Canvas>(), c => c.Name == "PART_TabMotionLayer");
        return (window, tabs, layer);
    }

    /// <summary>Runs the window until the closing header's animation is under way, and returns that header.</summary>
    private static Control RunUntilExitAnimates(Canvas layer)
    {
        var header = Assert.Single(layer.Children);
        double progress = 0;
        header.PropertyChanged += (_, e) =>
        {
            if (e.Property.Name == "TabMotionProgress") progress = (double)e.NewValue!;
        };
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return progress > 0;
        }, TimeSpan.FromSeconds(15)), "the close animation started");
        Assert.InRange(progress, double.Epsilon, Math.BitDecrement(1d));
        Assert.Contains(header, layer.Children);
        return header;
    }

    private static Task<bool> CloseTabAsync(MainWindow window, TabItem tab) =>
        (Task<bool>)WindowTestSupport.Invoke(window, "CloseTabAsync", tab, true)!;
}
