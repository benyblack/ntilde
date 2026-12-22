using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Ntilde.Controls;
using Ntilde.Shell;
using Ntilde.Shell.Theming;

namespace Ntilde;

public partial class MainWindow
{
    private Rect? GetPaneBoundsInWindow(TerminalPane pane)
    {
        if (pane.Bounds.Width <= 0 || pane.Bounds.Height <= 0 ||
            pane.TranslatePoint(default, this) is not Point start ||
            pane.TranslatePoint(new Point(pane.Bounds.Width, pane.Bounds.Height), this) is not Point end)
        {
            return null;
        }

        return new Rect(start, end);
    }

    private void AnimatePaneBounds(TerminalPane pane, Control? root, Rect previous, bool lift = true, bool resize = true)
    {
        pane.StopPaneBoundsMotion();
        if (GetPaneBoundsInWindow(pane) is not { } target || target.Width <= 0 || target.Height <= 0) return;
        if (!resize) previous = new Rect(previous.Position, target.Size);
        if (previous == target) return;

        // The layout and PTY size are already final. Animate only the focused pane's visual,
        // above any siblings coming back into view during restore.
        var layers = new List<(Control Control, int ZIndex)>();
        for (Control? child = lift ? pane : null; child != null && child != root; child = child.GetVisualParent() as Control)
        {
            layers.Add((child, child.ZIndex));
            child.ZIndex = Math.Max(1, child.ZIndex);
        }

        _ = pane.AnimatePaneBoundsFromAsync(previous, target, () =>
        {
            foreach (var (child, zIndex) in layers) child.ZIndex = zIndex;
        });
    }

    private sealed record ClosingSplitFrame(Grid Split, IBrush Background, IBrush? Dim, Rect PaneBounds, Rect DividerBounds, bool ByColumns);

    // Where the closing pane was, and its color: the space it gives up shrinks as a plain block. Not a picture of its
    // text, because decoration must not hold up the close. Waiting for one from the compositor left a gap in which the
    // next close was refused and the window could go away with the pane's shell still running, and drawing one here has
    // no bound: it takes the terminal's lock, and can decode images and shape a screen of new glyphs.
    private ClosingSplitFrame? GetClosingSplitFrame(TerminalPane pane, TabItem tab)
    {
        if (!IsSelectedTab(tab) || !pane.IsEffectivelyVisible || pane.Clip != null || pane.RenderTransform != null ||
            pane.Parent is not Grid { Children.Count: 3 } split ||
            split.Children.OfType<GridSplitter>().FirstOrDefault() is not { } divider ||
            !pane.IsArrangeValid || !split.IsArrangeValid || // just moved by another close: its bounds are from its old place
            pane.Bounds.Width <= 0 || pane.Bounds.Height <= 0 ||
            pane.TranslatePoint(default, PaneCloseLayer) is not Point paneOrigin ||
            divider.TranslatePoint(default, PaneCloseLayer) is not Point dividerOrigin ||
            ShouldReduceMotion() ||
            PresentedBackground(pane) is not { } background)
        {
            return null;
        }

        IBrush? dim = pane.InactiveOverlay.IsVisible ? pane.InactiveOverlay.Background : null;
        return new ClosingSplitFrame(split, background, dim, new Rect(paneOrigin, pane.Bounds.Size),
            new Rect(dividerOrigin, divider.Bounds.Size), divider.ResizeDirection == GridResizeDirection.Columns);
    }

    // The background the pane shows, or null when that cannot be told at once: another thread is writing to the
    // terminal, or its program is inside a synchronized update, whose colors the screen does not show yet.
    // Always opaque, also in a translucent window: the pane that takes over the space is already drawn underneath.
    private IBrush? PresentedBackground(TerminalPane pane)
    {
        if (pane.Buffer is not { } buffer) return ThemeBrush(ThemeKeys.WindowBg);
        if (!buffer.Lock.TryEnterReadLock(0)) return null;
        try
        {
            var color = buffer.PresentedDefaultBackground;
            return buffer.IsSynchronizedOutput ? null : new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        }
        finally { buffer.Lock.ExitReadLock(); }
    }

    private async Task AnimateClosingSplitAsync(ClosingSplitFrame frame, TabItem tab, Control survivor)
    {
        var tabs = this.FindControl<TabControl>("Tabs");
        if (tabs == null || !PaneCloseLayer.IsAttachedToVisualTree()) return;

        var area = frame.PaneBounds.Union(frame.DividerBounds);
        var pane = frame.PaneBounds.Translate(new Vector(-area.X, -area.Y));
        bool leading = frame.ByColumns
            ? frame.PaneBounds.X < frame.DividerBounds.X
            : frame.PaneBounds.Y < frame.DividerBounds.Y;
        var overlay = new ClosingSplitOverlay(pane, frame.ByColumns, leading,
            frame.Background, frame.Dim, ThemeBrush(ThemeKeys.Fg3))
        {
            Width = area.Width,
            Height = area.Height,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(overlay, area.X);
        Canvas.SetTop(overlay, area.Y);

        using var cancellation = new CancellationTokenSource();
        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => cancellation.Cancel();
        void OnResize(object? sender, SizeChangedEventArgs e) => cancellation.Cancel();
        void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(tabs.SelectedItem, tab))
            {
                cancellation.Cancel();
            }
        }

        PaneCloseLayer.Children.Add(overlay);
        tabs.SelectionChanged += OnTabSelectionChanged;
        survivor.DetachedFromVisualTree += OnDetached;
        overlay.DetachedFromVisualTree += OnDetached;
        PaneCloseLayer.SizeChanged += OnResize;
        try
        {
            var motion = new Animation
            {
                Duration = DesktopMotion.LayoutDuration,
                Easing = new CubicEaseInOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(0),
                        Setters = { new Setter(ClosingSplitOverlay.ProgressProperty, 0d) }
                    },
                    new KeyFrame
                    {
                        Cue = new Cue(1),
                        Setters = { new Setter(ClosingSplitOverlay.ProgressProperty, 1d) }
                    }
                }
            };
            await motion.RunAsync(overlay, cancellation.Token);
        }
        finally
        {
            tabs.SelectionChanged -= OnTabSelectionChanged;
            survivor.DetachedFromVisualTree -= OnDetached;
            overlay.DetachedFromVisualTree -= OnDetached;
            PaneCloseLayer.SizeChanged -= OnResize;
            PaneCloseLayer.Children.Remove(overlay);
        }
    }

    private sealed class ClosingSplitOverlay(Rect pane, bool byColumns, bool leading,
        IBrush background, IBrush? dim, IBrush divider) : Control
    {
        internal static readonly StyledProperty<double> ProgressProperty =
            AvaloniaProperty.Register<ClosingSplitOverlay, double>("Progress");

        static ClosingSplitOverlay() => AffectsRender<ClosingSplitOverlay>(ProgressProperty);

        public override void Render(DrawingContext context)
        {
            double remaining = 1 - GetValue(ProgressProperty);
            if (remaining <= 0) return;

            const double thickness = 2;
            Rect visible, movingDivider;
            if (byColumns)
            {
                double width = pane.Width * remaining;
                visible = new Rect(leading ? pane.X : pane.Right - width, pane.Y, width, pane.Height);
                movingDivider = new Rect(leading ? visible.Right : visible.X - thickness, pane.Y, thickness, pane.Height);
            }
            else
            {
                double height = pane.Height * remaining;
                visible = new Rect(pane.X, leading ? pane.Y : pane.Bottom - height, pane.Width, height);
                movingDivider = new Rect(pane.X, leading ? visible.Bottom : visible.Y - thickness, pane.Width, thickness);
            }

            context.DrawRectangle(background, null, visible);
            if (dim != null) context.DrawRectangle(dim, null, visible);
            context.DrawRectangle(divider, null, movingDivider);
        }
    }
}
