using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Ntilde.AgentHost;
using Ntilde.Controls;
using Ntilde.Pty;
using Ntilde.Shell;

namespace Ntilde;

public partial class MainWindow
{
    private bool _agentPaneResizeInProgress;

    /// <summary>Marshal an eligible visible-pane resize onto this window's dispatcher without activating tabs.</summary>
    async Task<AgentPaneResizeResult?> IAgentActionExecutor.ResizePaneAsync(Guid paneId, int cols, int rows, CancellationToken cancellationToken)
    {
        var operation = await Dispatcher.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pane = _paneOwnerTab.Keys.FirstOrDefault(candidate => candidate.PaneId == paneId);
            if (_agentPaneResizeInProgress || pane == null || !CanAgentResizePane(pane)) return null;
            if (!TryGetPaneResizeSize(pane.TermView, cols, rows, out var targetSize)) return null;

            _agentPaneResizeInProgress = true;
            try { return await new AgentPaneResizeOperation(this, pane, cols, rows, cancellationToken).RunAsync(targetSize); }
            finally { _agentPaneResizeInProgress = false; }
        }, DispatcherPriority.Normal, cancellationToken);
        return await operation.ConfigureAwait(false);
    }

    private bool TryGetPaneResizeSize(TerminalView view, int cols, int rows, out Size target)
    {
        var layout = new AgentPaneResizeLayout(ClientSize, view.Bounds.Size,
            new Size(view.Metrics.CellWidth, view.Metrics.CellHeight),
            new Size(MinWidth, MinHeight), new Size(MaxWidth, MaxHeight));
        return AgentPaneResizeGeometry.TryGetClientSize(layout, cols, rows, out target);
    }

    /// <summary>Only one visible direct local pane may own the normal window's sizing operation.</summary>
    private bool CanAgentResizePane(TerminalPane pane)
    {
        // Match AgentHost registration: restored command-based panes with no profile are local.
        if (!IsVisible || !pane.IsEffectivelyVisible || !ReferenceEquals(TopLevel.GetTopLevel(pane), this) ||
            !CanResize || WindowState != WindowState.Normal || _isFocusMode ||
            !ReferenceEquals(_currentPane, pane) || pane.Profile?.Type == ConnectionType.SSH ||
            pane.Session?.IsProcessRunning != true || pane.TermView.DefersBufferResizeToSession ||
            !_paneOwnerTab.TryGetValue(pane, out var tab))
        {
            return false;
        }
        return ReferenceEquals(this.FindControl<TabControl>("Tabs")?.SelectedItem, tab)
            && _paneOwnerTab.Count(pair => ReferenceEquals(pair.Value, tab)) == 1;
    }

    /// <summary>UI-thread lease with a responsive-UI observation timeout; it never activates tabs or directly resizes VT.</summary>
    private sealed class AgentPaneResizeOperation
    {
        private readonly MainWindow _window;
        private readonly TerminalPane _pane;
        private readonly TerminalView _view;
        private readonly Ntilde.VT.TerminalBuffer _buffer;
        private readonly ITerminalSession _session;
        private readonly int _cols;
        private readonly int _rows;
        private readonly CancellationToken _cancellationToken;
        private readonly TaskCompletionSource<AgentPaneResizeResult?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal AgentPaneResizeOperation(MainWindow window, TerminalPane pane, int cols, int rows, CancellationToken cancellationToken)
        {
            _window = window; _pane = pane; _view = pane.TermView;
            _buffer = pane.Buffer ?? throw new InvalidOperationException("The pane buffer is unavailable.");
            _session = pane.Session ?? throw new InvalidOperationException("The pane session is unavailable.");
            _cols = cols; _rows = rows; _cancellationToken = cancellationToken;
        }

        /// <summary>Observe existing layout/session dispatch; a blocked UI can delay timeout delivery and cleanup.</summary>
        internal async Task<AgentPaneResizeResult?> RunAsync(Size targetSize)
        {
            _view.ResizeDispatchCompleted += OnResizeCompleted;
            _window.Closed += OnClosed;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var cancelled = _cancellationToken.Register(() => _completion.TrySetCanceled(_cancellationToken));
            // Sampling and event teardown require the UI thread. Callers must bound their transport
            // separately: synchronous resize work or a stalled dispatcher can delay this timeout.
            using var expired = deadline.Token.Register(() => _window.Dispatcher.Post(CompletePartial, DispatcherPriority.Background));
            try
            {
                TryCompleteExact();
                if (!_completion.Task.IsCompleted)
                {
                    _window.Width = targetSize.Width;
                    _window.Height = targetSize.Height;
                    _window.Dispatcher.Post(TryCompleteExact, DispatcherPriority.Background);
                }
                return await _completion.Task;
            }
            finally
            {
                _view.ResizeDispatchCompleted -= OnResizeCompleted;
                _window.Closed -= OnClosed;
            }
        }

        private void OnResizeCompleted(int cols, int rows)
            => _window.Dispatcher.Post(TryCompleteExact, DispatcherPriority.Background);

        private void OnClosed(object? sender, EventArgs args) => _completion.TrySetResult(null);

        /// <summary>Read actual geometry without waiting; unavailable identity and a temporarily busy buffer are distinct.</summary>
        private bool TrySnapshot(out AgentPaneResizeResult? observed)
        {
            observed = null;
            if (!_window.CanAgentResizePane(_pane) || !ReferenceEquals(_pane.Buffer, _buffer) || !ReferenceEquals(_pane.Session, _session))
                return true;
            int viewCols = _view.Cols, viewRows = _view.Rows;
            var delivered = _view.LastCompletedResizeDispatch;
            if (!AgentPaneResizeObservation.TryRead(_buffer, viewCols, viewRows, delivered, out var actual)) return false;
            observed = actual;
            return true;
        }

        /// <summary>Only current matching view/buffer/completed-dispatch facts may complete early.</summary>
        private void TryCompleteExact()
        {
            if (_completion.Task.IsCompleted) return;
            if (!TrySnapshot(out var observed)) return;
            if (observed == null || observed.Value.LayoutSettled && observed.Value.Cols == _cols && observed.Value.Rows == _rows)
                _completion.TrySetResult(observed);
        }

        /// <summary>At the UI-delivered timeout return measured facts, or unavailable if no safe sample exists.</summary>
        private void CompletePartial()
        {
            if (_completion.Task.IsCompleted) return;
            TrySnapshot(out var observed);
            _completion.TrySetResult(observed);
        }
    }
}
