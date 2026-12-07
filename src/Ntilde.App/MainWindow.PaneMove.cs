using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Ntilde.Controls;
using Ntilde.Shell.Theming;

namespace Ntilde;

public partial class MainWindow
{
    private Action? _cancelPaneMovePreview;

    private async Task MovePaneAsync(MoveDirection direction)
    {
        _cancelPaneMovePreview?.Invoke();
        if (!TryGetSelectedTab(out var tab) || _currentPane is not { Parent: Grid sourceGrid } source ||
            FindAdjacentPane(source, direction) is not { Parent: Grid targetGrid } target ||
            ReferenceEquals(source, target)) return;

        source.StopPaneBoundsMotion();
        target.StopPaneBoundsMotion();
        Rect? sourceBounds = null;
        Rect? targetBounds = null;
        if (IsVisible && !ShouldReduceMotion() && PaneCloseLayer.IsAttachedToVisualTree())
        {
            sourceBounds = GetPaneBoundsInWindow(source);
            targetBounds = GetPaneBoundsInWindow(target);
            if (sourceBounds.HasValue && targetBounds.HasValue && !await PreviewPaneMoveAsync(target)) return;
        }

        // The user can switch tabs, focus a different pane, or modify the split during the preview.
        if (!IsSelectedTab(tab) || !ReferenceEquals(_currentPane, source) ||
            source.Parent != sourceGrid || target.Parent != targetGrid || FindAdjacentPane(source, direction) != target) return;
        if (sourceBounds is { } previewSource && targetBounds is { } previewTarget &&
            (GetPaneBoundsInWindow(source) != previewSource || GetPaneBoundsInWindow(target) != previewTarget)) return;

        SwapPaneSlots(source, sourceGrid, target, targetGrid);
        UpdateActivePane(source);
        FocusPaneTerminal(source, defer: true);
        UpdatePaneAutomationLabels();
        RefreshLayoutModelForTab(tab);

        if (sourceBounds is { } sourceBefore && targetBounds is { } targetBefore)
        {
            UpdateLayout();
            var root = tab.Content as Control;
            AnimatePaneBounds(target, root, targetBefore, lift: false, resize: false);
            AnimatePaneBounds(source, root, sourceBefore, resize: false);
        }
    }

    private async Task<bool> PreviewPaneMoveAsync(TerminalPane target)
    {
        if (target.TranslatePoint(default, PaneCloseLayer) is not Point origin) return false;
        var cue = new Border
        {
            Name = "PaneMovePreview",
            Width = target.Bounds.Width,
            Height = target.Bounds.Height,
            Background = ThemeBrush(ThemeKeys.AccentDim),
            BorderBrush = ThemeBrush(ThemeKeys.AccentBorder),
            BorderThickness = new Thickness(2),
            Opacity = 0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(cue, origin.X);
        Canvas.SetTop(cue, origin.Y);

        using var cancellation = new CancellationTokenSource();
        Action cancel = cancellation.Cancel;
        _cancelPaneMovePreview = cancel;
        target.DetachedFromVisualTree += OnDetached;
        SizeChanged += OnResized;
        PaneCloseLayer.Children.Add(cue);
        try
        {
            await ChromeFade.RunAsync(cue, 0, 0.65, cancellation.Token, TimeSpan.FromMilliseconds(85));
            return !cancellation.IsCancellationRequested && IsVisible;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            PaneCloseLayer.Children.Remove(cue);
            target.DetachedFromVisualTree -= OnDetached;
            SizeChanged -= OnResized;
            if (_cancelPaneMovePreview == cancel) _cancelPaneMovePreview = null;
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => cancellation.Cancel();
        void OnResized(object? sender, SizeChangedEventArgs e) => cancellation.Cancel();
    }

    private static void SwapPaneSlots(TerminalPane source, Grid sourceGrid, TerminalPane target, Grid targetGrid)
    {
        int sourceIndex = sourceGrid.Children.IndexOf(source);
        int targetIndex = targetGrid.Children.IndexOf(target);
        var slot = (Row: Grid.GetRow(source), Column: Grid.GetColumn(source),
            RowSpan: Grid.GetRowSpan(source), ColumnSpan: Grid.GetColumnSpan(source));
        CopyGridPlacement(target, source);
        Grid.SetRow(target, slot.Row);
        Grid.SetColumn(target, slot.Column);
        Grid.SetRowSpan(target, slot.RowSpan);
        Grid.SetColumnSpan(target, slot.ColumnSpan);

        if (sourceGrid == targetGrid)
        {
            sourceGrid.Children.Move(sourceIndex, targetIndex);
            sourceGrid.Children.Move(sourceIndex < targetIndex ? targetIndex - 1 : targetIndex + 1, sourceIndex);
        }
        else
        {
            sourceGrid.Children.RemoveAt(sourceIndex);
            targetGrid.Children.RemoveAt(targetIndex);
            sourceGrid.Children.Insert(sourceIndex, target);
            targetGrid.Children.Insert(targetIndex, source);
        }
    }
}
