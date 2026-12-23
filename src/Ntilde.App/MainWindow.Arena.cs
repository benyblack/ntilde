using Ntilde.Shell;
using Ntilde.Views.Arena;

namespace Ntilde;

public partial class MainWindow
{
    private AgentArenaWindow? _agentArenaWindow;
    private Task? _arenaCloseSettled;
    private bool _updateWaitingForArena;
    private Action? _shutdownAfterArenaCloses;

    private void ShowAgentArena()
    {
        if (_teardownDone || _updateWaitingForArena || _arenaCloseSettled is not null) return;
        if (_agentArenaWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        string? cwd = _currentPane?.Profile?.Type == ConnectionType.Local
            ? _currentPane.CurrentWorkingDirectory
            : null;
        ShowOwnedAgentArena(new AgentArenaWindow(cwd));
    }

    internal void ShowOwnedAgentArena(AgentArenaWindow arena)
    {
        arena.Closed += (_, _) => _agentArenaWindow = null;
        _agentArenaWindow = arena;
        arena.Show(this);
    }

    internal bool HoldCloseForArena(Action? shutdown = null)
    {
        if (_teardownDone) return false;
        if (_updateWaitingForArena) return true;
        if (_arenaCloseSettled is not null)
        {
            _shutdownAfterArenaCloses ??= shutdown;
            return true;
        }

        if (_agentArenaWindow?.CompleteOperationBeforeClosing() is not { IsCompleted: false } operation) return false;
        _shutdownAfterArenaCloses = shutdown;
        _arenaCloseSettled = ResumeCloseAfterArenaAsync(operation);
        return true;
    }

    private async Task ResumeCloseAfterArenaAsync(Task operation)
    {
        try
        {
            await operation;
            Action? shutdown = _shutdownAfterArenaCloses;
            _shutdownAfterArenaCloses = null;
            _arenaCloseSettled = null;
            if (_teardownDone || _updateWaitingForArena) return;

            if (shutdown is null) Close();
            else shutdown();
        }
        catch (Exception ex)
        {
            AppLogger.Log($"[MainWindow] closing after the Agent Arena settled failed: {ex}");
        }
    }
}
