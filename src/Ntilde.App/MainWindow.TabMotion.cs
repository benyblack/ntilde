using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Ntilde.Shell;

namespace Ntilde;

public partial class MainWindow
{
    private static readonly StyledProperty<double> TabMotionProgressProperty =
        AvaloniaProperty.RegisterAttached<MainWindow, Control, double>("TabMotionProgress");

    /// <summary>How long a tab header takes to arrive or leave. A test lengthens it to act while the motion runs.</summary>
    internal TimeSpan TabMotionDuration { get; set; } = DesktopMotion.LayoutDuration;

    private Action? _stopTabExit;
    private readonly Dictionary<TabItem, Action> _stopTabEntrances = new();

    // Measure the slot in the strip independently of any render transform on its header.
    private static Point? GetTabLayoutOrigin(TabItem tab, Visual relativeTo) =>
        tab.GetVisualParent()?.TranslatePoint(tab.Bounds.Position, relativeTo);

    private void AnimateTabEntrance(TabItem tab)
    {
        _stopTabExit?.Invoke();
        if (!IsVisible || _isFocusMode || ShouldReduceMotion()) return;

        var distance = _isVerticalTabStrip ? new Vector(0, 14) : new Vector(20, 0);
        var offset = new TranslateTransform();
        CancellationTokenSource? activeAnimation = null;
        _stopTabEntrances.Add(tab, Stop);
        tab.RenderTransform = offset;
        UpdateFrame(0);
        tab.LayoutUpdated += OnFirstLayout;
        tab.DetachedFromVisualTree += OnDetached;

        void UpdateFrame(double progress)
        {
            double remaining = 1 - progress;
            offset.X = distance.X * remaining;
            offset.Y = distance.Y * remaining;
            tab.Opacity = 0.18 + progress * 0.82;
        }

        void OnFirstLayout(object? sender, EventArgs e)
        {
            if (tab.Bounds.Width <= 0 || tab.Bounds.Height <= 0) return;
            tab.LayoutUpdated -= OnFirstLayout;
            // The new terminal also does its first layout here. Start on a render tick
            // so that work can finish before the header's animation clock starts.
            RequestAnimationFrame(frameTime =>
            {
                if (ReferenceEquals(tab.RenderTransform, offset)) _ = RunAsync();
            });
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Stop();

        void OnProgress(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TabMotionProgressProperty)
                UpdateFrame(tab.GetValue(TabMotionProgressProperty));
        }

        void ClearMotion()
        {
            if (!_stopTabEntrances.Remove(tab)) return;
            tab.LayoutUpdated -= OnFirstLayout;
            tab.DetachedFromVisualTree -= OnDetached;
            tab.PropertyChanged -= OnProgress;
            if (ReferenceEquals(tab.RenderTransform, offset)) tab.ClearValue(RenderTransformProperty);
            tab.ClearValue(OpacityProperty);
        }

        void Stop()
        {
            ClearMotion();
            activeAnimation?.Cancel();
        }

        async Task RunAsync()
        {
            using var cancellation = new CancellationTokenSource();
            activeAnimation = cancellation;
            tab.SetValue(TabMotionProgressProperty, 1);
            tab.PropertyChanged += OnProgress;
            try
            {
                await CreateTabMotion().RunAsync(tab, cancellation.Token);
            }
            finally
            {
                activeAnimation = null;
                ClearMotion();
                tab.ClearValue(TabMotionProgressProperty);
            }
        }
    }

    private sealed record TabExit(Grid Strip, Canvas Layer, Bitmap Bitmap, Rect Bounds, bool Vertical,
        Dictionary<TabItem, Point> OldOrigins);

    private TabExit? CaptureTabExit(TabControl tabs, TabItem closing)
    {
        _stopTabExit?.Invoke();
        if (!IsVisible || _isFocusMode || tabs.Items.Count < 2 ||
            closing.Bounds.Width <= 0 || closing.Bounds.Height <= 0 ||
            FindTabTemplatePart<Grid>("PART_TabHeaderContent") is not { } strip ||
            FindTabTemplatePart<Canvas>("PART_TabMotionLayer") is not { } layer ||
            FindTabHeaderScrollViewer() is not { } scroll ||
            GetTabLayoutOrigin(closing, strip) is not Point origin)
        {
            return null;
        }

        var bounds = new Rect(origin, closing.Bounds.Size);
        var viewport = new Rect(new Point(scroll.Offset.X, scroll.Offset.Y), scroll.Viewport);
        if (!bounds.Intersects(viewport) || ShouldReduceMotion()) return null;

        var oldOrigins = new Dictionary<TabItem, Point>();
        foreach (var tab in tabs.Items.OfType<TabItem>())
        {
            if (!ReferenceEquals(tab, closing) && tab.RenderTransform == null &&
                GetTabLayoutOrigin(tab, strip) is Point oldOrigin &&
                new Rect(oldOrigin, tab.Bounds.Size).Intersects(viewport))
            {
                oldOrigins.Add(tab, oldOrigin);
            }
        }

        // Capture at one pixel per layout unit. The strip compositor applies the display
        // scale when it draws the closing image in the original tab slot.
        var size = PixelSize.FromSize(bounds.Size, 1);
        RenderTargetBitmap? bitmap = null;
        try
        {
            bitmap = new RenderTargetBitmap(size);
            bitmap.Render(closing);
            return new TabExit(strip, layer, bitmap, bounds, _isVerticalTabStrip, oldOrigins);
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            AppLogger.Log($"Tab close snapshot failed: {ex.Message}");
            return null;
        }
    }

    private async Task AnimateTabExitAsync(TabExit exit)
    {
        using Bitmap bitmap = exit.Bitmap;
        if (!exit.Layer.IsAttachedToVisualTree()) return;

        var header = new ClosingTabHeader(bitmap, exit.Vertical)
        {
            Width = exit.Bounds.Width,
            Height = exit.Bounds.Height,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(header, exit.Bounds.X);
        Canvas.SetTop(header, exit.Bounds.Y);

        using var cancellation = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offsets = new List<(TabItem Tab, TranslateTransform Transform, Vector Delta)>();
        _stopTabExit = Stop;
        exit.Strip.LayoutUpdated += OnNewLayout;
        SizeChanged += OnWindowResized;
        header.DetachedFromVisualTree += OnDetached;
        header.PropertyChanged += OnProgress;
        try
        {
            exit.Layer.Children.Add(header);
            await ready.Task.WaitAsync(cancellation.Token);
            await CreateTabMotion().RunAsync(header, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            ClearMotion();
        }

        void OnNewLayout(object? sender, EventArgs e)
        {
            exit.Strip.LayoutUpdated -= OnNewLayout;
            foreach (var (tab, oldOrigin) in exit.OldOrigins)
            {
                if (tab.RenderTransform == null && GetTabLayoutOrigin(tab, exit.Strip) is Point newOrigin)
                {
                    var delta = oldOrigin - newOrigin;
                    if (delta == default) continue;

                    var offset = new TranslateTransform(delta.X, delta.Y);
                    tab.RenderTransform = offset;
                    offsets.Add((tab, offset, delta));
                }
            }
            ready.TrySetResult();
        }

        void OnProgress(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != TabMotionProgressProperty) return;

            double remaining = 1 - header.GetValue(TabMotionProgressProperty);
            foreach (var (_, offset, delta) in offsets)
            {
                offset.X = delta.X * remaining;
                offset.Y = delta.Y * remaining;
            }
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Stop();

        void OnWindowResized(object? sender, SizeChangedEventArgs e) => Stop();

        void Stop()
        {
            // Cancel first. ClearMotion takes the header out of the tree, and Avalonia completes an animation whose
            // control left it: this method then runs to its end inside that call and disposes the cancellation source.
            cancellation.Cancel();
            ClearMotion();
        }

        void ClearMotion()
        {
            if (_stopTabExit == Stop) _stopTabExit = null;
            exit.Strip.LayoutUpdated -= OnNewLayout;
            SizeChanged -= OnWindowResized;
            header.DetachedFromVisualTree -= OnDetached;
            header.PropertyChanged -= OnProgress;
            foreach (var (tab, offset, _) in offsets)
            {
                if (ReferenceEquals(tab.RenderTransform, offset)) tab.ClearValue(RenderTransformProperty);
            }
            exit.Layer.Children.Remove(header);
        }
    }

    private Animation CreateTabMotion() => new()
    {
        Duration = TabMotionDuration,
        Easing = new CubicEaseInOut(),
        FillMode = FillMode.Forward,
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(TabMotionProgressProperty, 0d) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(TabMotionProgressProperty, 1d) } }
        }
    };

    private sealed class ClosingTabHeader(Bitmap bitmap, bool vertical) : Control
    {
        static ClosingTabHeader() => AffectsRender<ClosingTabHeader>(TabMotionProgressProperty);

        public override void Render(DrawingContext context)
        {
            double remaining = 1 - GetValue(TabMotionProgressProperty);
            if (remaining <= 0) return;

            var area = new Rect(Bounds.Size);
            var clip = vertical
                ? new Rect(0, 0, area.Width, area.Height * remaining)
                : new Rect(0, 0, area.Width * remaining, area.Height);
            using (context.PushClip(clip))
            using (context.PushOpacity(remaining))
            {
                context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), area);
            }
        }
    }
}
