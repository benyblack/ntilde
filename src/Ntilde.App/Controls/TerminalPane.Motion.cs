using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Ntilde.Shell;

namespace Ntilde.Controls;

public partial class TerminalPane
{
    private static readonly StyledProperty<double> PaneBoundsProgressProperty =
        AvaloniaProperty.Register<TerminalPane, double>("PaneBoundsProgress", 1);
    private Action? _stopPaneBoundsMotion;

    /// <summary>
    /// Draws the whole pane into <paramref name="target"/> for its closing animation. UI thread only. False when the
    /// picture must not be used (<see cref="TerminalView.RenderClosingFrame"/>).
    /// </summary>
    internal bool RenderClosingFrame(RenderTargetBitmap target) => TermView.RenderClosingFrame(target, this);

    internal void StopPaneBoundsMotion() => _stopPaneBoundsMotion?.Invoke();

    internal async Task AnimatePaneBoundsFromAsync(Rect previous, Rect target, Action onCompleted)
    {
        var oldOrigin = RenderTransformOrigin;
        var scale = new ScaleTransform();
        var offset = new TranslateTransform();
        var transform = new TransformGroup { Children = { scale, offset } };
        RenderTransformOrigin = RelativePoint.TopLeft;
        RenderTransform = transform;
        UpdateFrame(0);

        using var cancellation = new CancellationTokenSource();
        bool cleared = false;
        _stopPaneBoundsMotion = Stop;
        DetachedFromVisualTree += OnDetached;
        SizeChanged += OnResized;
        PropertyChanged += OnProgress;
        try
        {
            await new Animation
            {
                Duration = TimeSpan.FromMilliseconds(150),
                Easing = new CubicEaseInOut(),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(PaneBoundsProgressProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(PaneBoundsProgressProperty, 1d) } }
                }
            }.RunAsync(this, cancellation.Token);
        }
        finally
        {
            ClearMotion();
        }

        void ClearMotion()
        {
            if (cleared) return;
            cleared = true;
            _stopPaneBoundsMotion = null;
            DetachedFromVisualTree -= OnDetached;
            SizeChanged -= OnResized;
            PropertyChanged -= OnProgress;
            if (ReferenceEquals(RenderTransform, transform))
            {
                ClearValue(RenderTransformProperty);
                RenderTransformOrigin = oldOrigin;
            }
            onCompleted();
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Stop();
        void OnResized(object? sender, SizeChangedEventArgs e) => Stop();
        void Stop()
        {
            ClearMotion();
            cancellation.Cancel();
        }

        void OnProgress(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == PaneBoundsProgressProperty) UpdateFrame(GetValue(PaneBoundsProgressProperty));
        }

        void UpdateFrame(double progress)
        {
            double remaining = 1 - progress;
            scale.ScaleX = 1 + (previous.Width / target.Width - 1) * remaining;
            scale.ScaleY = 1 + (previous.Height / target.Height - 1) * remaining;
            offset.X = (previous.X - target.X) * remaining;
            offset.Y = (previous.Y - target.Y) * remaining;
        }
    }

    private static readonly StyledProperty<Rect> SplitRevealBoundsProperty =
        AvaloniaProperty.Register<TerminalPane, Rect>("SplitRevealBounds");

    private bool _isFindBarOpen;
    private Action? _stopFindBarFade;

    private void SetFindBarOpen(bool open)
    {
        if (_isFindBarOpen == open) return;
        double from = SearchPanel.IsVisible ? SearchPanel.Opacity : 0;
        _isFindBarOpen = open;
        CancelFindBarFade();
        bool animate = IsEffectivelyVisible && TopLevel.GetTopLevel(this) is MainWindow window && !window.ShouldReduceMotion();
        SearchPanel.IsVisible = open || animate;
        SearchPanel.IsHitTestVisible = open;

        if (open)
        {
            SetFindFieldsFocusable(true);
            SearchBox.Focus();
            PerformSearch();
        }
        else
        {
            TermView.Focus();
            TermView.ClearSearch();
            SetFindFieldsFocusable(false);
        }

        if (animate && Math.Abs(from - (open ? 1 : 0)) >= 0.001)
            _ = FadeFindBarAsync(from, open);
        else
            SearchPanel.IsVisible = open;
    }

    private void SetFindFieldsFocusable(bool focusable)
    {
        SearchBox.Focusable = focusable;
        SearchCaseSensitive.Focusable = focusable;
        SearchRegex.Focusable = focusable;
    }

    private void CancelFindBarFade()
    {
        if (_stopFindBarFade is not { } stop) return;
        _stopFindBarFade = null;
        stop();
        SearchPanel.ClearValue(OpacityProperty);
        SearchPanel.IsVisible = _isFindBarOpen;
    }

    private async Task FadeFindBarAsync(double from, bool open)
    {
        using var cancellation = new CancellationTokenSource();
        Action stop = cancellation.Cancel;
        _stopFindBarFade = stop;
        SearchPanel.Opacity = open ? from : 0;
        try
        {
            await ChromeFade.RunAsync(SearchPanel, from, open ? 1 : 0, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (_stopFindBarFade == stop)
            {
                _stopFindBarFade = null;
                SearchPanel.IsVisible = open;
                SearchPanel.ClearValue(OpacityProperty);
            }
        }
    }

    internal void UpdateBroadcastOutline(bool enabled, bool pulse)
    {
        BroadcastTargetOutline.IsVisible = enabled;
        if (!enabled) BroadcastPulse.Classes.Remove("animate-broadcast");
        else if (pulse)
        {
            BroadcastPulse.Classes.Remove("animate-broadcast");
            BroadcastPulse.Classes.Add("animate-broadcast");
        }
    }

    private void PulseSearchMatch()
    {
        if (!IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not MainWindow window || window.ShouldReduceMotion()) return;

        foreach (var bounds in TermView.GetActiveSearchMatchBounds())
        {
            var outline = new Border { Width = bounds.Width, Height = bounds.Height };
            Canvas.SetLeft(outline, bounds.X);
            Canvas.SetTop(outline, bounds.Y);
            SearchMatchPulseLayer.Children.Add(outline);
        }

        if (SearchMatchPulseLayer.Children.Count > 0) SearchMatchPulseLayer.Classes.Add("animate-match");
    }

    private void ClearSearchMatchPulse()
    {
        if (SearchMatchPulseLayer.Children.Count == 0) return;
        SearchMatchPulseLayer.Classes.Remove("animate-match");
        SearchMatchPulseLayer.Children.Clear();
    }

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
