using Ntilde.Mux.Contracts;
using Ntilde.Pty;
using Ntilde.Shell.Mux;

namespace Ntilde.Tests.Shell.Mux;

public sealed class ContinueWorkWorkspaceTests
{
    private static readonly Guid SshProfile = Guid.Parse("ad2762ba-4237-44db-a58f-85fdec0d700a");
    private static readonly MuxEndpointId Host = MuxEndpointId.ForSsh(SshProfile);
    private static readonly Guid PiSession = Guid.Parse("53f3efbc-bcbd-447e-baba-a4ab2f5c247d");
    private static readonly Guid ShellSession = Guid.Parse("59d14d5c-01ca-4b13-bb98-aabdaa6da816");

    [Fact]
    public void Local_workspace_keeps_only_ssh_ids_that_match_their_saved_profile()
    {
        PaneNode remote = Pane(PiSession);
        PaneNode local = new() { MuxSessionId = ShellSession.ToString(), MuxEndpoint = "local" };
        PaneNode foreign = Pane(ShellSession);
        foreign.SshProfileId = Guid.NewGuid().ToString();
        NtildeSession capture = Workspace(new PaneNode { Type = NodeType.Split, Children = [remote, local, foreign] });

        NtildeSession saved = ContinueWorkWorkspace.KeepSshSessions(capture);

        SavedSshSession session = Assert.Single(ContinueWorkWorkspace.GetSessions(saved));
        Assert.Equal((Host, PiSession), (session.Endpoint, session.Id));
        Assert.Null(saved.Tabs[0].Root!.Children[1].MuxSessionId);
        Assert.Null(saved.Tabs[0].Root!.Children[2].MuxEndpoint);
        Assert.NotNull(local.MuxSessionId);
        Assert.NotNull(foreign.MuxSessionId);
    }

    [Theory]
    [InlineData(MuxSessionRestoreState.Live, "Still running")]
    [InlineData(MuxSessionRestoreState.ShellRestored, "Fresh shell restored")]
    [InlineData(MuxSessionRestoreState.ProgramRestarted, "Program launched · awaiting confirmation")]
    [InlineData(MuxSessionRestoreState.ProgramResumed, "Program resumed")]
    [InlineData(MuxSessionRestoreState.ShellFallback, "Shell restored · program unavailable")]
    [InlineData(null, "Running · recovery status unavailable")]
    public void Displays_daemon_disposition_and_sanitizes_remote_text(MuxSessionRestoreState? outcome, string state)
    {
        IReadOnlyList<SavedSshSession> saved = ContinueWorkWorkspace.GetSessions(Workspace(Pane(PiSession)));
        var listing = new MuxPickerHostListing(Host, "devbox",
            [new SessionSummary { SessionId = PiSession, Running = true, Title = "pi\u001b\u202e", Cwd = "/srv/project\u0007", RestoreState = outcome }],
            null);

        ContinueWorkSessionRow row = Assert.Single(ContinueWorkWorkspace.BuildRows(saved, listing));

        Assert.Equal(("pi", "/srv/project", state, true), (row.Title, row.WorkingDirectory, row.State, row.CanOpen));
    }

    [Fact]
    public void Reports_missing_only_after_successful_listing_and_matches_the_exact_host()
    {
        MuxEndpointId other = MuxEndpointId.ForSsh(Guid.NewGuid());
        IReadOnlyList<SavedSshSession> saved =
            [new SavedSshSession(Host, PiSession, "dev"), new SavedSshSession(other, PiSession, "other")];

        ContinueWorkSessionRow missing = Assert.Single(ContinueWorkWorkspace.BuildRows(saved, new(Host, "devbox", [], null)));
        ContinueWorkSessionRow offline = Assert.Single(ContinueWorkWorkspace.BuildRows(saved, new(Host, "devbox", null, MuxPickerHostError.TimedOut)));

        Assert.Equal(("dev", "Session missing", false), (missing.Title, missing.State, missing.CanOpen));
        Assert.Equal(("dev", "Status unavailable", false), (offline.Title, offline.State, offline.CanOpen));
    }

    [Fact]
    public void Projects_only_pending_questions_for_the_matching_running_saved_session()
    {
        var question = new MuxPendingQuestion(Guid.NewGuid(), "Approve these changes?\u001b\u202e");
        var pi = new SessionSummary
        {
            SessionId = PiSession,
            Running = true,
            RestoreState = MuxSessionRestoreState.ProgramResumed,
            PendingQuestion = question
        };
        var other = pi with { SessionId = ShellSession };
        IReadOnlyList<SavedSshSession> saved = [new(Host, PiSession, "pi")];
        ContinueWorkSessionRow Row(SessionSummary session) =>
            Assert.Single(ContinueWorkWorkspace.BuildRows(saved, new(Host, "devbox", [other, session], null)));

        Assert.Equal(question with { Text = "Approve these changes?" }, Row(pi).PendingQuestion);
        Assert.Equal(question.Id, Row(pi with { RestoreState = MuxSessionRestoreState.Live }).PendingQuestion?.Id);
        Assert.Null(Row(pi with { RestoreState = MuxSessionRestoreState.ProgramRestarted }).PendingQuestion);
        Assert.Null(Row(pi with { Running = false }).PendingQuestion);
        Assert.Null(Row(pi with { Faulted = true }).PendingQuestion);
        Assert.Null(Row(pi with { PendingQuestion = null }).PendingQuestion);
        Assert.Empty(ContinueWorkWorkspace.BuildRows(saved, new(MuxEndpointId.ForSsh(Guid.NewGuid()), "other", [pi], null)));
    }

    [Fact]
    public void Exited_and_faulted_sessions_cannot_open_even_if_they_previously_resumed()
    {
        var listing = new MuxPickerHostListing(Host, "devbox",
            [
                new SessionSummary { SessionId = PiSession, ExitCode = 7, RestoreState = MuxSessionRestoreState.ProgramResumed },
                new SessionSummary { SessionId = ShellSession, Running = true, Faulted = true, RestoreState = MuxSessionRestoreState.ShellRestored },
            ], null);
        IReadOnlyList<SavedSshSession> saved = [new(Host, PiSession, "pi"), new(Host, ShellSession, "shell")];

        IReadOnlyList<ContinueWorkSessionRow> rows = ContinueWorkWorkspace.BuildRows(saved, listing);

        Assert.Equal(["Exited (7)", "Session unavailable"], rows.Select(row => row.State));
        Assert.All(rows, row => Assert.False(row.CanOpen));
    }

    [Fact]
    public void Rebuilds_the_saved_split_around_available_sessions_as_shared_attachments()
    {
        PaneNode pi = Pane(PiSession);
        PaneNode shell = Pane(ShellSession);
        PaneNode local = new() { Command = "do not run", MuxSessionId = Guid.NewGuid().ToString() };
        PaneNode duplicate = Pane(PiSession);
        var workspace = Workspace(new PaneNode
        {
            Type = NodeType.Split,
            SplitOrientation = 1,
            Children = [pi, local, shell, duplicate],
            Sizes = ["1*", "2*", "3*", "4*"],
        });
        workspace.Tabs[0].TabId = Guid.NewGuid().ToString();
        workspace.Tabs[0].ActivePaneId = shell.PaneId;

        TabSession continued = Assert.Single(ContinueWorkWorkspace.BuildTabs(workspace, Host, new HashSet<Guid> { PiSession, ShellSession }));
        PaneNode split = Assert.IsType<PaneNode>(continued.Root);

        Assert.Null(continued.TabId);
        Assert.Equal(1, split.SplitOrientation);
        Assert.Equal(["1*", "3*"], split.Sizes);
        Assert.Equal([PiSession.ToString(), ShellSession.ToString()], split.Children.Select(child => child.MuxSessionId));
        Assert.All(split.Children, child => Assert.True(child.MuxShared));
        Assert.Equal(split.Children[1].PaneId, continued.ActivePaneId);
        Assert.NotEqual(shell.PaneId, continued.ActivePaneId);
        Assert.All(split.Children, child => Assert.Null(child.Command));
        Assert.False(pi.MuxShared);
    }

    [Fact]
    public void Collapses_a_split_when_only_one_session_came_back()
    {
        NtildeSession workspace = Workspace(new PaneNode
        {
            Type = NodeType.Split,
            Children = [Pane(PiSession), Pane(ShellSession)],
        });

        TabSession tab = Assert.Single(ContinueWorkWorkspace.BuildTabs(workspace, Host, new HashSet<Guid> { ShellSession }));

        Assert.Equal(NodeType.Leaf, tab.Root!.Type);
        Assert.Equal(ShellSession.ToString(), tab.Root.MuxSessionId);
        Assert.Empty(ContinueWorkWorkspace.BuildTabs(workspace, Host, new HashSet<Guid>()));
    }

    private static NtildeSession Workspace(PaneNode pane) => new() { Tabs = [new TabSession { Root = pane, Title = "dev" }] };

    private static PaneNode Pane(Guid id) => new()
    {
        PaneId = Guid.NewGuid().ToString(),
        SshProfileId = SshProfile.ToString(),
        MuxEndpoint = Host.ToString(),
        MuxSessionId = id.ToString(),
    };
}
