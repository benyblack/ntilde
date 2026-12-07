using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Styling;

namespace Ntilde.Controls;

internal static class ChromeFade
{
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(150);

    internal static Task RunAsync(Visual visual, double from, double to, CancellationToken token, TimeSpan? duration = null) => new Animation
    {
        Duration = duration ?? Duration,
        Easing = new CubicEaseOut(),
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, from) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, to) } }
        }
    }.RunAsync(visual, token);
}
