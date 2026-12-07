using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Ntilde.Controls;
using Ntilde.Shell;

namespace Ntilde;

public partial class MainWindow
{
    private Action? _stopFocusModeMotion;

    private bool PrepareFocusModeMotion()
    {
        _stopFocusModeMotion?.Invoke();
        return IsVisible && !ShouldReduceMotion();
    }

    private IEnumerable<Control> FocusModeToolbarItems() =>
        this.FindControl<StackPanel>("TitleBarItemsHost")?.Children
            .Where(item => item.IsEffectivelyVisible && item.Name != "AgentObserveIndicator") ?? [];

    private Action? CaptureFocusModeChrome()
    {
        var frames = new List<(Image Visual, RenderTargetBitmap Bitmap)>();
        if (FindTabTemplatePart<Grid>("PART_TabSidebar") is { } sidebar) Capture(sidebar);
        if (this.FindControl<StackPanel>("TitleBarItemsHost") is { } toolbar)
        {
            // The observe light stays live in both modes. Keep it out of the fading copy.
            var light = this.FindControl<Button>("AgentObserveIndicator");
            Capture(toolbar, light?.IsEffectivelyVisible == true ? light.Bounds.Left : null);
        }

        if (frames.Count == 0) return null;
        return () =>
        {
            foreach (var frame in frames) FocusModeMotionLayer.Children.Add(frame.Visual);
            _ = RunFocusModeFadeAsync([FocusModeMotionLayer], outgoing: true, Release);
        };

        void Capture(Control control, double? rightEdge = null)
        {
            if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0 ||
                rightEdge is <= 0 || control.TranslatePoint(default, FocusModeMotionLayer) is not Point origin) return;

            RenderTargetBitmap? bitmap = null;
            try
            {
                double scale = RenderScaling;
                bitmap = new RenderTargetBitmap(PixelSize.FromSize(control.Bounds.Size, scale), new Vector(96 * scale, 96 * scale));
                bitmap.Render(control);
                var frame = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Fill,
                    Width = control.Bounds.Width,
                    Height = control.Bounds.Height,
                    Clip = rightEdge is { } right ? new RectangleGeometry(new Rect(0, 0, right, control.Bounds.Height)) : null
                };
                Canvas.SetLeft(frame, origin.X);
                Canvas.SetTop(frame, origin.Y);
                frames.Add((frame, bitmap));
            }
            catch (Exception ex)
            {
                bitmap?.Dispose();
                AppLogger.Log($"Focus Mode chrome snapshot failed: {ex.Message}");
            }
        }

        void Release()
        {
            foreach (var (visual, bitmap) in frames)
            {
                FocusModeMotionLayer.Children.Remove(visual);
                visual.Source = null;
                bitmap.Dispose();
            }
            FocusModeMotionLayer.ClearValue(OpacityProperty);
        }
    }

    private void FadeInFocusModeChrome()
    {
        var controls = FocusModeToolbarItems().ToList();
        if (FindTabTemplatePart<Grid>("PART_TabSidebar") is { } sidebar) controls.Add(sidebar);
        _ = RunFocusModeFadeAsync(controls, outgoing: false);
    }

    private async Task RunFocusModeFadeAsync(IReadOnlyList<Control> controls, bool outgoing, Action? release = null)
    {
        using var cancellation = new CancellationTokenSource();
        _stopFocusModeMotion = Stop;
        Closed += OnClosed;
        try
        {
            if (outgoing)
            {
                // Changing the decoration template can consume part of a frame. Start
                // the outgoing fade after the final layout has a chance to render.
                var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                RequestAnimationFrame(_ => frame.TrySetResult());
                await frame.Task.WaitAsync(cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                FocusModeMotionLayer.Opacity = 0;
            }

            SizeChanged += OnResized;
            await Task.WhenAll(controls.Select(control => ChromeFade.RunAsync(control,
                outgoing ? 1 : 0, outgoing ? 0 : control.Opacity, cancellation.Token)));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            Closed -= OnClosed;
            SizeChanged -= OnResized;
            if (_stopFocusModeMotion == Stop) _stopFocusModeMotion = null;
            Release();
        }

        void OnClosed(object? sender, EventArgs e) => Stop();
        void OnResized(object? sender, SizeChangedEventArgs e) => Stop();
        void Release()
        {
            release?.Invoke();
            release = null;
        }

        void Stop()
        {
            Release();
            cancellation.Cancel();
        }
    }
}
