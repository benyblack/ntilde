using Ntilde.Shell;
using Ntilde.Views.Arena;

namespace Ntilde;

public partial class MainWindow
{
    private AgentArenaWindow? _agentArenaWindow;

    private void ShowAgentArena()
    {
        if (_teardownDone) return;
        if (_agentArenaWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        string? cwd = _currentPane?.Profile?.Type == ConnectionType.Local
            ? _currentPane.CurrentWorkingDirectory
            : null;
        var arena = new AgentArenaWindow(cwd);
        arena.Closed += (_, _) => _agentArenaWindow = null;
        _agentArenaWindow = arena;
        arena.Show(this);
    }
}
