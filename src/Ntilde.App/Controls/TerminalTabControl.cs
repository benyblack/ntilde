using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Ntilde.Controls;

internal sealed class TerminalTabControl : TabControl
{
    private readonly TerminalTabCrossfade _crossfade = new();

    internal Func<bool>? CanCrossfade { get; set; }

    protected override Type StyleKeyOverride => typeof(TabControl);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == SelectedItemProperty)
        {
            // Select the transition before TabControl updates its content presenters.
            // A switch during a fade takes over immediately from the previous transition.
            PageTransition = !_crossfade.IsRunning &&
                change.OldValue is TabItem { Content: Control outgoing } previous &&
                change.NewValue is TabItem { Bounds.Width: > 0, Bounds.Height: > 0 } &&
                Items.Contains(previous) && outgoing.IsAttachedToVisualTree() &&
                CanCrossfade?.Invoke() == true
                ? _crossfade
                : null;
        }

        base.OnPropertyChanged(change);
    }

    private sealed class TerminalTabCrossfade : IPageTransition
    {
        private readonly CrossFade _animation = new(TimeSpan.FromMilliseconds(150))
        {
            // The presenters are reused when a switch interrupts the fade.
            FillMode = FillMode.None,
            FadeInEasing = new CubicEaseInOut(),
            FadeOutEasing = new CubicEaseInOut()
        };

        internal bool IsRunning { get; private set; }

        public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
        {
            if (from is not Control outgoing || to == null) return;

            bool wasHitTestVisible = outgoing.IsHitTestVisible;
            outgoing.IsHitTestVisible = false;
            outgoing.ZIndex = 0;
            to.ZIndex = 1;
            IsRunning = true;
            try
            {
                await _animation.Start(from, to, cancellationToken);
            }
            finally
            {
                outgoing.IsHitTestVisible = wasHitTestVisible;
                IsRunning = false;
            }
        }
    }
}
