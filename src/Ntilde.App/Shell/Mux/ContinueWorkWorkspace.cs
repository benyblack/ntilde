using Ntilde.Mux.Contracts;
using Ntilde.Pty;
using Ntilde.Shell.Mux.Remote;

namespace Ntilde.Shell.Mux;

internal sealed record SavedSshSession(MuxEndpointId Endpoint, Guid Id, string TabTitle);

internal sealed record ContinueWorkSessionRow(Guid Id, string Title, string State, string? WorkingDirectory, bool CanOpen,
    MuxPendingQuestion? PendingQuestion = null);

internal static class ContinueWorkWorkspace
{
    internal static NtildeSession KeepSshSessions(NtildeSession workspace) =>
        SessionManager.WithoutMuxIds(workspace, node => !TryGetSession(node, out _, out _));

    internal static IReadOnlyList<SavedSshSession> GetSessions(NtildeSession workspace)
    {
        var result = new List<SavedSshSession>();
        var seen = new HashSet<(MuxEndpointId, Guid)>();
        foreach (TabSession tab in workspace.Tabs)
        {
            Visit(tab.Root, tab.Title);
        }
        return result;

        void Visit(PaneNode? node, string title)
        {
            if (node is null) return;
            if (TryGetSession(node, out MuxEndpointId endpoint, out Guid id) && seen.Add((endpoint, id)))
                result.Add(new SavedSshSession(endpoint, id, title));
            foreach (PaneNode child in node.Children) Visit(child, title);
        }
    }

    private static bool TryGetSession(PaneNode? node, out MuxEndpointId endpoint, out Guid id)
    {
        id = default;
        endpoint = default;
        return node is { Type: NodeType.Leaf }
            && Guid.TryParse(node.MuxSessionId, out id) && id != Guid.Empty
            && MuxEndpointId.TryParse(node.MuxEndpoint, out endpoint)
            && endpoint.SshProfileId is Guid expectedProfile && expectedProfile != Guid.Empty
            && Guid.TryParse(node.SshProfileId, out Guid profile) && profile == expectedProfile;
    }

    internal static IReadOnlyList<ContinueWorkSessionRow> BuildRows(
        IReadOnlyList<SavedSshSession> saved,
        MuxPickerHostListing listing)
    {
        var byId = new Dictionary<Guid, SessionSummary>();
        if (listing.Error is null && listing.Sessions is { } sessions)
        {
            foreach (SessionSummary session in sessions)
                byId.TryAdd(session.SessionId, session);
        }

        return [.. saved.Where(entry => entry.Endpoint == listing.Endpoint).Select(entry =>
        {
            byId.TryGetValue(entry.Id, out SessionSummary? session);
            string title = RemoteOutputText.Quote(string.IsNullOrWhiteSpace(session?.Title) ? entry.TabTitle : session.Title);
            string? cwd = string.IsNullOrWhiteSpace(session?.Cwd) ? null : RemoteOutputText.Quote(session.Cwd);
            string state = listing.Error is not null ? "Status unavailable" : Describe(session);
            return new ContinueWorkSessionRow(entry.Id, title, state, cwd, session is { Running: true, Faulted: false },
                ReadPendingQuestion(session));
        })];
    }

    private static MuxPendingQuestion? ReadPendingQuestion(SessionSummary? session)
    {
        if (session is not
            {
                Running: true, Faulted: false,
                RestoreState: MuxSessionRestoreState.Live or MuxSessionRestoreState.ProgramResumed,
                PendingQuestion: { Id: var id, Text: { Length: > 0 and <= MuxPendingQuestion.MaxTextLength } text } question,
            } || id == Guid.Empty)
            return null;

        string display = RemoteOutputText.Clean(text).Trim();
        return display.Length == 0 ? null : question with { Text = display };
    }

    private static string Describe(SessionSummary? session) => session switch
    {
        null => "Session missing",
        { Faulted: true } => "Session unavailable",
        { Running: false, ExitCode: int exitCode } => $"Exited ({exitCode})",
        { Running: false } => "Exited",
        { RestoreState: MuxSessionRestoreState.Live } => "Still running",
        { RestoreState: MuxSessionRestoreState.ShellRestored } => "Fresh shell restored",
        { RestoreState: MuxSessionRestoreState.ShellFallback } => "Shell restored · program unavailable",
        { RestoreState: MuxSessionRestoreState.ProgramRestarted } => "Program launched · awaiting confirmation",
        { RestoreState: MuxSessionRestoreState.ProgramResumed } => "Program resumed",
        _ => "Running · recovery status unavailable",
    };

    internal static IReadOnlyList<TabSession> BuildTabs(NtildeSession workspace, MuxEndpointId endpoint, IReadOnlySet<Guid> available)
    {
        // Only the chosen host's available, unopened sessions enter the new tabs. Rebuilding the
        // saved split around these leaves does not respawn a closed session or move an open pane.
        var tabs = new List<TabSession>();
        var remaining = new HashSet<Guid>(available);
        foreach (TabSession source in workspace.Tabs)
        {
            var paneIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            PaneNode? root = Clone(source.Root, paneIds);
            if (root is null) continue;
            tabs.Add(new TabSession
            {
                Title = RemoteOutputText.Quote(source.Title),
                UserTitle = source.UserTitle is null ? null : RemoteOutputText.Quote(source.UserTitle),
                IsPinned = source.IsPinned,
                IsProtected = source.IsProtected,
                Root = root,
                ActivePaneId = source.ActivePaneId is { } active ? paneIds.GetValueOrDefault(active) : null,
                ZoomedPaneId = source.ZoomedPaneId is { } zoomed ? paneIds.GetValueOrDefault(zoomed) : null,
            });
        }
        return tabs;

        PaneNode? Clone(PaneNode? node, Dictionary<string, string> paneIds)
        {
            if (node is null) return null;
            if (node.Type == NodeType.Leaf)
            {
                if (!TryGetSession(node, out MuxEndpointId savedEndpoint, out Guid id) ||
                    savedEndpoint != endpoint || !remaining.Remove(id))
                    return null;

                string paneId = Guid.NewGuid().ToString();
                if (node.PaneId is { } oldId) paneIds.TryAdd(oldId, paneId);
                return new PaneNode
                {
                    Type = NodeType.Leaf,
                    PaneId = paneId,
                    SshProfileId = node.SshProfileId,
                    MuxSessionId = id.ToString("D"),
                    MuxEndpoint = endpoint.ToString(),
                    // Shared attach only. If the session ends between listing and opening,
                    // existing shared-attach handling doesn't start a replacement shell.
                    MuxShared = true,
                };
            }

            var split = new PaneNode { Type = NodeType.Split, SplitOrientation = node.SplitOrientation };
            for (int i = 0; i < node.Children.Count; i++)
            {
                if (Clone(node.Children[i], paneIds) is not { } child) continue;
                split.Children.Add(child);
                split.Sizes.Add(i < node.Sizes.Count ? node.Sizes[i] : "1*");
            }
            return split.Children.Count switch
            {
                0 => null,
                1 => split.Children[0],
                _ => split,
            };
        }
    }
}
