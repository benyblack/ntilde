namespace Ntilde.AgentHost;

internal sealed record AgentInboxItem(
    Guid PaneId,
    string Title,
    string Profile,
    AgentNeedsUserReason Reason,
    DateTimeOffset Since);

internal static class AgentInbox
{
    /// <summary>
    /// The pane IDs and their current ownership come from the owning window. A shell at a prompt has status AwaitingInput,
    /// even with precise shell integration, so only an explicit needs-user signal makes an item.
    /// </summary>
    internal static IReadOnlyList<AgentInboxItem> Read(
        AgentSessionRegistry registry, IEnumerable<(Guid PaneId, bool OpenedByAgent)> openPanes, bool observeEnabled)
    {
        if (!observeEnabled) return [];

        var items = new List<AgentInboxItem>();
        foreach (Guid paneId in openPanes.Where(pane => pane.OpenedByAgent).Select(pane => pane.PaneId).Distinct())
        {
            if (!registry.TryGet(paneId, out var registration) || registration.Kind != "ssh")
                continue;

            var status = registration.StatusMachine.Snapshot();
            if (status is { Kind: AgentSessionStatusKind.Exited, NeedsUser: { } reason })
            {
                items.Add(new AgentInboxItem(
                    paneId, registration.Title, registration.ProfileName, reason, status.StatusSince));
            }
        }

        return items.OrderByDescending(item => item.Since).ThenBy(item => item.PaneId).ToArray();
    }
}
