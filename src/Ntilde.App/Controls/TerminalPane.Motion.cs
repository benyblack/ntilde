using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Ntilde.Shell;

namespace Ntilde.Controls;

public partial class TerminalPane
{
    private static readonly StyledProperty<Rect> SplitRevealBoundsProperty =
        AvaloniaProperty.Register<TerminalPane, Rect>("SplitRevealBounds");

    internal void PulseSplitFocus(Func<bool> shouldReduceMotion)
    {
        if (!FocusBorder.IsVisible) return;

        FocusPulse.Classes.Remove("animate-focus");
        if (!shouldReduceMotion())
        {
            FocusPulse.Classes.Add("animate-focus");
        }
    }

    internal void RevealFromSplitter(GridSplitter splitter, Orientation orientation)
    {
        // The pane is laid out at its final size immediately. Only the visible area grows,
        // so the terminal does not reflow or send a PTY resize for each animation frame.
        var split = Parent;
        var clip = new RectangleGeometry();
        var dividerOffset = new TranslateTransform();
        var originalDividerTransform = splitter.RenderTransform;
        Clip = clip;
        CancellationTokenSource? activeAnimation = null;
        SizeChanged += OnSizeChanged;
        DetachedFromVisualTree += OnDetached;
        StartWhenSized(Bounds.Size);

        void OnSizeChanged(object? sender, SizeChangedEventArgs e)
        {
            if (activeAnimation == null)
            {
                StartWhenSized(e.NewSize);
            }
            else
            {
                CancelReveal();
            }
        }

        void StartWhenSized(Size size)
        {
            if (size.Width <= 0 || size.Height <= 0) return;
            if (!ReferenceEquals(Parent, split))
            {
                ClearReveal();
                return;
            }

            _ = AnimateAsync(size);
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => CancelReveal();

        void OnSplitterPressed(object? sender, PointerPressedEventArgs e) => CancelReveal();

        void CancelReveal()
        {
            ClearReveal();
            activeAnimation?.Cancel();
        }

        void ClearReveal()
        {
            SizeChanged -= OnSizeChanged;
            DetachedFromVisualTree -= OnDetached;
            PropertyChanged -= OnRevealBoundsChanged;
            splitter.RemoveHandler(PointerPressedEvent, OnSplitterPressed);
            splitter.Classes.Remove("splitter-revealing");
            if (ReferenceEquals(splitter.RenderTransform, dividerOffset))
            {
                splitter.RenderTransform = originalDividerTransform;
            }
            if (ReferenceEquals(Clip, clip))
            {
                ClearValue(ClipProperty);
            }
        }

        void ApplyRevealBounds(Rect bounds)
        {
            dividerOffset.X = bounds.X;
            dividerOffset.Y = bounds.Y;
            clip.Rect = bounds;
        }

        void OnRevealBoundsChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == SplitRevealBoundsProperty)
            {
                ApplyRevealBounds(GetValue(SplitRevealBoundsProperty));
            }
        }

        async Task AnimateAsync(Size size)
        {
            using var cancellation = new CancellationTokenSource();
            activeAnimation = cancellation;
            // Both the clip and the divider start at the outer edge. The divider travels
            // to its final slot as the newly exposed space becomes part of the new pane.
            var start = orientation == Orientation.Horizontal
                ? new Rect(size.Width, 0, 0, size.Height)
                : new Rect(0, size.Height, size.Width, 0);
            var end = new Rect(size);
            splitter.RenderTransform = dividerOffset;
            splitter.Classes.Add("splitter-revealing");
            splitter.AddHandler(PointerPressedEvent, OnSplitterPressed, RoutingStrategies.Tunnel);
            ApplyRevealBounds(start);
            SetValue(SplitRevealBoundsProperty, end);
            PropertyChanged += OnRevealBoundsChanged;
            var reveal = new Animation
            {
                Duration = DesktopMotion.LayoutDuration,
                Easing = new CubicEaseInOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(0),
                        Setters = { new Setter(SplitRevealBoundsProperty, start) }
                    },
                    new KeyFrame
                    {
                        Cue = new Cue(1),
                        Setters = { new Setter(SplitRevealBoundsProperty, end) }
                    }
                }
            };

            try
            {
                await reveal.RunAsync(this, cancellation.Token);
                if (!cancellation.IsCancellationRequested)
                {
                    ApplyRevealBounds(end);
                }
            }
            finally
            {
                activeAnimation = null;
                ClearReveal();
                ClearValue(SplitRevealBoundsProperty);
            }
        }
    }
}
