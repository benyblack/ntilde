using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Ntilde.Shell;
using Ntilde.Tests.Infra;
using Xunit;

namespace Ntilde.Tests.Core;

public sealed class CommandPaletteMotionTests : IDisposable, IClassFixture<TestAppDataRoot>
{
    public void Dispose() => TestMainWindowFactory.DisposeCreatedWindows();

    [AvaloniaFact]
    public void Palette_focuses_immediately_and_refreshes_motion_preference_on_each_open()
    {
        var window = TestMainWindowFactory.Create();
        bool reduceMotion = false;
        var search = window.FindControl<TextBox>("CommandSearchBox")!;
        window.ShouldReduceMotion = () =>
        {
            Assert.Same(search, window.FocusManager!.GetFocusedElement());
            return reduceMotion;
        };
        var panel = window.FindControl<Border>("CommandPalettePanel")!;
        var overlay = window.FindControl<Grid>("CommandPaletteOverlay")!;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var terminal = window.FocusManager!.GetFocusedElement();
        Assert.NotNull(terminal);
        var transform = Assert.IsType<TranslateTransform>(panel.RenderTransform);
        bool faded = false;
        bool slid = false;
        panel.PropertyChanged += (_, e) => faded |= e.Property == Border.OpacityProperty && panel.Opacity < 1;
        transform.PropertyChanged += (_, e) => slid |= e.Property == TranslateTransform.YProperty && transform.Y < 0;

        window.PressShortcut("command_palette", "Ctrl+Shift+P");

        Assert.True(overlay.IsVisible);
        Assert.Same(search, window.FocusManager.GetFocusedElement());
        window.KeyTextInput("settings");
        Assert.Equal("settings", search.Text);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Assert.True(faded);
        Assert.True(slid);

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

        Assert.False(overlay.IsVisible);
        Assert.Same(terminal, window.FocusManager.GetFocusedElement());

        faded = false;
        slid = false;
        reduceMotion = true;
        window.PressShortcut("command_palette", "Ctrl+Shift+P");

        Assert.True(overlay.IsVisible);
        Assert.Equal(1d, panel.Opacity);
        Assert.Equal(0d, transform.Y);
        Assert.Same(search, window.FocusManager.GetFocusedElement());
        window.KeyTextInput("split");
        Assert.Equal("split", search.Text);
        Assert.False(faded);
        Assert.False(slid);
    }

    [Theory]
    [InlineData("[KDE]", "AnimationDurationFactor=0", true)]
    [InlineData("[KDE]", "AnimationDurationFactor = 0.000", true)]
    [InlineData("[KDE]", "AnimationDurationFactor=0.25", false)]
    [InlineData("[General]", "AnimationDurationFactor=0", false)]
    public void Kde_reads_instant_animation_from_the_kde_group(string section, string setting, bool expected)
    {
        Assert.Equal(expected, DesktopMotion.KdeReducesMotion([section, setting]));
    }
}
