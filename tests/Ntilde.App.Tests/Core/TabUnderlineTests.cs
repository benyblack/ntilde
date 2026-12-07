using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Ntilde.Tests.Core;

public sealed class TabUnderlineTests : IDisposable, IClassFixture<TestAppDataRoot>
{
    public void Dispose() => TestMainWindowFactory.DisposeCreatedWindows();

    [AvaloniaFact]
    public void Underline_slides_to_the_new_tab_and_snaps_when_motion_is_reduced()
    {
        var window = TestMainWindowFactory.Create();
        bool reduceMotion = true;
        window.ShouldReduceMotion = () => reduceMotion;
        var tabs = window.FindControl<TabControl>("Tabs")!;
        var first = AddTab(tabs, "Build", 96);
        var second = AddTab(tabs, "Longer logs", 156);
        tabs.SelectedItem = first;
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var underline = FindPart<Border>(tabs, "PART_TabSelectionUnderline");
        var content = FindPart<Grid>(tabs, "PART_TabHeaderContent");
        AssertAligned(first, content, underline, underline.RenderTransform);
        Assert.Null(underline.Transitions);
        var oldBorder = FindPart<Border>(first, "PART_Border");
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(oldBorder.BorderBrush).Color);

        reduceMotion = false;
        tabs.SelectedItem = second;
        Assert.Same(second.Content, tabs.SelectedContent);
        Dispatcher.UIThread.RunJobs();

        var transition = Assert.IsType<TransformOperationsTransition>(Assert.Single(underline.Transitions!));
        Assert.Equal(TimeSpan.FromMilliseconds(140), transition.Duration);
        AssertAligned(second, content, underline, underline.GetBaseValue(Visual.RenderTransformProperty).Value);

        reduceMotion = true;
        tabs.SelectedItem = first;
        Assert.Same(first.Content, tabs.SelectedContent);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(underline.Transitions);
        AssertAligned(first, content, underline, underline.RenderTransform);
    }

    [AvaloniaFact]
    public void Underline_tracks_scrolling_and_reordered_tabs()
    {
        var window = TestMainWindowFactory.Create();
        window.Width = 800;
        window.ShouldReduceMotion = static () => false;
        var tabs = window.FindControl<TabControl>("Tabs")!;
        for (int i = 0; i < 5; i++)
        {
            AddTab(tabs, $"Tab {i}", 124);
        }
        var last = AddTab(tabs, "Last", 124);
        tabs.SelectedItem = last;
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var content = FindPart<Grid>(tabs, "PART_TabHeaderContent");
        var underline = FindPart<Border>(tabs, "PART_TabSelectionUnderline");
        var scroll = FindPart<ScrollViewer>(tabs, "PART_TabHeaderScrollViewer");
        scroll.Offset = new Vector(scroll.Extent.Width - scroll.Viewport.Width, 0);
        Dispatcher.UIThread.RunJobs();

        Assert.True(scroll.Offset.X > 0);
        AssertAligned(last, content, underline, underline.RenderTransform);
        Assert.Equal(last.TranslatePoint(new Point(0, last.Bounds.Height), scroll),
            underline.TranslatePoint(new Point(0, underline.Bounds.Height), scroll));

        window.MoveSelectedTab(-1);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(last, tabs.SelectedItem);
        Assert.Null(underline.Transitions);
        AssertAligned(last, content, underline, underline.RenderTransform);
    }

    private static TabItem AddTab(TabControl tabs, string name, double width)
    {
        var tab = new TabItem { Header = name, Width = width, Content = new Border() };
        tabs.Items.Add(tab);
        return tab;
    }

    private static T FindPart<T>(Control parent, string name) where T : Control =>
        Assert.Single(parent.GetVisualDescendants().OfType<T>(), control => control.Name == name);

    private static void AssertAligned(TabItem tab, Grid content, Border underline, ITransform? transform)
    {
        Assert.True(underline.IsVisible);
        var origin = tab.TranslatePoint(new Point(0, tab.Bounds.Height - underline.Height), content)!.Value;
        Assert.NotNull(transform);
        Assert.Equal(origin.X, transform.Value.M31);
        Assert.Equal(origin.Y, transform.Value.M32);
        Assert.Equal(tab.Bounds.Width, transform.Value.M11);
    }
}
