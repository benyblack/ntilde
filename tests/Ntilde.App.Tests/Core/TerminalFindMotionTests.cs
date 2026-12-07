using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Ntilde.Controls;
using Ntilde.Shell;
using Ntilde.Tests.Infra;
using Ntilde.VT;

namespace Ntilde.Tests.Core;

public sealed class TerminalFindMotionTests : IDisposable, IClassFixture<TestAppDataRoot>
{
    public void Dispose() => TestMainWindowFactory.DisposeCreatedWindows();

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_find_bar_transfers_focus_before_its_fade_finishes(bool reduceMotion)
    {
        var (window, pane) = OpenTerminal();
        window.ShouldReduceMotion = () => reduceMotion;
        var search = pane.FindControl<Border>("SearchPanel")!;
        var input = pane.FindControl<TextBox>("SearchBox")!;
        var close = pane.FindControl<Button>("SearchClose")!;

        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ObserveFade(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.OpacityProperty && search.Opacity == 1) opened.TrySetResult();
            if (e.Property == Visual.IsVisibleProperty && !search.IsVisible) closed.TrySetResult();
        }

        search.PropertyChanged += ObserveFade;
        try
        {
            pane.ToggleSearch();
            Assert.True(search.IsVisible);
            Assert.Same(input, window.FocusManager!.GetFocusedElement());
            Assert.Equal(reduceMotion ? 1 : 0, search.Opacity);
            if (!reduceMotion) await opened.Task.WaitAsync(TimeSpan.FromSeconds(15));

            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Same(pane.ActiveControl, window.FocusManager.GetFocusedElement());
            Assert.False(search.IsHitTestVisible);
            Assert.False(input.Focusable);
            Assert.Equal(!reduceMotion, search.IsVisible);
            if (!reduceMotion) await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(search.IsVisible);

            // Reverse again while an opening fade is pending. Only the latest state owns visibility.
            pane.ToggleSearch();
            pane.ToggleSearch();
            pane.ToggleSearch();
            Assert.True(search.IsVisible);
            Assert.True(search.IsHitTestVisible);
            Assert.Same(input, window.FocusManager.GetFocusedElement());
        }
        finally
        {
            search.PropertyChanged -= ObserveFade;
        }
    }

    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Match_navigation_emphasizes_the_selected_match_only_when_motion_is_enabled(bool reduceMotion, bool doubleWidth)
    {
        var (window, pane) = OpenTerminal();
        window.ShouldReduceMotion = () => reduceMotion;
        var view = Assert.IsType<TerminalView>(pane.ActiveControl);
        var overlay = pane.FindControl<Canvas>("SearchMatchPulseLayer")!;
        var buffer = view.Buffer!;
        const double renderScale = 1.3;
        view.SetRenderScalingForTest(renderScale);
        view.SetMetricsForTest(8.3f, 16.3f);
        var parser = new AnsiParser(buffer, false);
        parser.Process("\x1b[2;1Hneedle-motion\x1b[3;1H");
        if (doubleWidth) parser.Process("\x1b#6");
        parser.Process("next needle-motion");
        view.Search("needle-motion");
        Assert.Empty(overlay.Children);

        view.NextMatch();

        if (reduceMotion)
            Assert.Empty(overlay.Children);
        else
        {
            const int originPx = 5;
            const int cellWidthPx = 11;
            const int cellHeightPx = 21;
            int widthPx = cellWidthPx * (doubleWidth ? 2 : 1);
            var expected = new Rect((originPx + 5 * widthPx) / renderScale, 2 * cellHeightPx / renderScale,
                "needle-motion".Length * widthPx / renderScale, cellHeightPx / renderScale);
            var outline = Assert.Single(overlay.Children);
            window.UpdateLayout();
            Assert.Equal(expected, outline.Bounds);
            Assert.Contains("animate-match", overlay.Classes);
            Assert.False(overlay.IsHitTestVisible);
        }

        view.ClearSearch();
        Assert.Empty(overlay.Children);
    }

    private static (MainWindow Window, TerminalPane Pane) OpenTerminal()
    {
        var window = TestMainWindowFactory.Create();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var tabs = window.FindControl<TabControl>("Tabs")!;
        return (window, Assert.IsType<TerminalPane>(Assert.IsType<TabItem>(tabs.SelectedItem).Content));
    }
}
