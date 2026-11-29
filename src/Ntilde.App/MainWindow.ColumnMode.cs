using Avalonia;
using Ntilde.Controls;
using Ntilde.Pty;

namespace Ntilde;

public partial class MainWindow
{
    /// <summary>Apply a child-requested width in an active, resizable, single-pane window.</summary>
    internal bool TryResizeTerminalColumns(TerminalPane pane, RustPtySession session, int cols)
    {
        Dispatcher.VerifyAccess();
        if (_agentPaneResizeInProgress || !IsActive || !CanAgentResizePane(pane) ||
            !ReferenceEquals(pane.Session, session) || pane.Buffer is not { } buffer)
            return false;

        var view = pane.TermView;
        int rows = buffer.Rows;
        if (!view.TryBeginColumnResize(buffer.Cols, rows)) return false;

        double originalWidth = ClientSize.Width;
        bool windowChanged = false;
        bool accepted = false;
        try
        {
            if (cols != buffer.Cols)
            {
                if (!TryGetPaneResizeSize(view, cols, rows, out var target)) return false;
                var screen = Screens.ScreenFromWindow(this);
                if (screen is null || target.Width * screen.Scaling > screen.WorkingArea.Width) return false;

                windowChanged = true;
                Width = target.Width;
                UpdateLayout();
            }

            if (view.Cols != cols || view.Rows != rows || !session.TryResize(cols, rows, recordResize: false)) return false;
            buffer.Resize(cols, rows);
            view.CompleteColumnResize(cols, rows);
            if (windowChanged) pane.ReportInBandResize(cols, rows);
            accepted = true;
            return true;
        }
        finally
        {
            if (windowChanged && !accepted)
            {
                Width = originalWidth;
                UpdateLayout();
            }
            view.EndColumnResize();
        }
    }
}
