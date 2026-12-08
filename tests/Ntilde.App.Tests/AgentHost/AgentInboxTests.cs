using Ntilde.AgentHost;
using Ntilde.VT;

namespace Ntilde.AppTests.AgentHost;

public sealed class AgentInboxTests
{
    [Fact]
    public void Lists_only_explicitly_blocked_ssh_panes_in_the_window()
    {
        var registry = new AgentSessionRegistry();
        var blocked = Register(registry, "ssh");
        var otherWindow = Register(registry, "ssh");
        var ordinaryExit = Register(registry, "ssh");
        var prompt = Register(registry, "ssh");
        var local = Register(registry, "local");
        blocked.StatusMachine.NotifyExited(-1, AgentNeedsUserReason.ChangedHostKey);
        otherWindow.StatusMachine.NotifyExited(-1, AgentNeedsUserReason.Password);
        ordinaryExit.StatusMachine.NotifyExited(1);
        prompt.StatusMachine.NotifyPromptReady();
        local.StatusMachine.NotifyExited(-1, AgentNeedsUserReason.SignIn);

        var item = Assert.Single(AgentInbox.Read(
            registry,
            [(blocked.PaneId, true), (blocked.PaneId, true), (ordinaryExit.PaneId, true), (prompt.PaneId, true),
                (local.PaneId, true), (Guid.NewGuid(), true)],
            observeEnabled: true));

        Assert.Equal(blocked.PaneId, item.PaneId);
        Assert.Equal(AgentNeedsUserReason.ChangedHostKey, item.Reason);
        Assert.Equal("work", item.Title);
        Assert.Equal("devbox", item.Profile);
    }

    [Fact]
    public void Hides_items_when_observe_is_off_and_removes_them_after_retry_or_close()
    {
        var registry = new AgentSessionRegistry();
        var pane = Register(registry, "ssh");
        pane.StatusMachine.NotifyExited(-1, AgentNeedsUserReason.Passphrase);

        Assert.Empty(AgentInbox.Read(registry, [(pane.PaneId, true)], observeEnabled: false));
        Assert.Single(AgentInbox.Read(registry, [(pane.PaneId, true)], observeEnabled: true));
        Assert.Empty(AgentInbox.Read(registry, [(pane.PaneId, false)], observeEnabled: true));

        pane.StatusMachine.NotifySessionStarted();
        Assert.Empty(AgentInbox.Read(registry, [(pane.PaneId, true)], observeEnabled: true));

        pane.StatusMachine.NotifyExited(-1, AgentNeedsUserReason.Password);
        Assert.True(registry.Unregister(pane.PaneId));
        Assert.Empty(AgentInbox.Read(registry, [(pane.PaneId, true)], observeEnabled: true));
    }

    private static AgentSessionRegistration Register(AgentSessionRegistry registry, string kind)
    {
        var registration = new AgentSessionRegistration(
            Guid.NewGuid(), new TerminalBuffer(80, 24), "work", "devbox", kind, isActive: false);
        Assert.True(registry.Register(registration));
        return registration;
    }
}
