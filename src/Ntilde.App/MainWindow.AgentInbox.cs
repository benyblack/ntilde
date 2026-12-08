using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ntilde.AgentHost;
using Ntilde.Mux.Contracts;
using Ntilde.Shell;
using Ntilde.Shell.Mux;
using Ntilde.Shell.Mux.Remote;

namespace Ntilde;

public partial class MainWindow
{
    private Window? _agentInboxDialog;

    private abstract record InboxRow(Guid Id, string Heading, string Detail)
    {
        public sealed override string ToString() => Detail.Length == 0 ? Heading : $"{Heading}\n{Detail}";
    }

    private sealed record SshSignInInboxRow(AgentInboxItem Item)
        : InboxRow(Item.PaneId, DescribeInboxReason(Item.Reason), InboxLocation(Item.Profile, Item.Title));

    private sealed record WorkspaceQuestionInboxRow(
        ContinueWorkChoice Workspace, ContinueWorkSessionRow Session, MuxPendingQuestion Question)
        : InboxRow(Question.Id, Question.Text, InboxLocation(Workspace.Name, Session.Title));

    internal async Task ShowAgentInboxAsync()
    {
        if (_teardownDone) return;
        if (_agentInboxDialog is { } openDialog)
        {
            openDialog.Activate();
            return;
        }

        var dialog = CreateThemedDialogWindow("Agent Inbox", 560, 350, canResize: true);
        var list = new ListBox();
        AutomationProperties.SetName(list, "Agent Inbox items");
        var empty = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        var remoteStatus = new TextBlock
        {
            [DockPanel.DockProperty] = Dock.Top,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            IsVisible = false,
        };
        var focus = new Button { Content = "Focus Pane", IsDefault = true };
        var refresh = new Button { Content = "Refresh" };
        var close = new Button { Content = "Close", IsCancel = true };
        InboxRow? chosen = null;
        IReadOnlyList<ContinueWorkChoice>? workspaces = null;
        MuxEndpointId? heldEndpoint = null;
        WorkspaceQuestionInboxRow[] questions = [];
        InboxRow[] displayed = [];
        Task? refreshTask = null;
        bool checkingQuestion = false;
        using var dialogLifetime = new CancellationTokenSource();
        CancellationToken dialogClosed = dialogLifetime.Token;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        void Render()
        {
            bool observeEnabled = _settings.AgentAccessObserveEnabled;
            var signIns = AgentInbox.Read(AgentSessionRegistry.Instance,
                AllPanes().Select(pane => (pane.PaneId, pane.OpenedByAgent)), observeEnabled);
            InboxRow[] items = observeEnabled ? [.. signIns.Select(item => new SshSignInInboxRow(item)), .. questions] : [];
            if (!items.SequenceEqual(displayed))
            {
                var selection = list.SelectedItem as InboxRow;
                displayed = items;
                list.ItemsSource = items;
                list.SelectedItem = (selection is null ? null :
                    items.FirstOrDefault(item => item.Id == selection.Id && item.GetType() == selection.GetType()))
                    ?? items.FirstOrDefault();
            }

            list.IsVisible = items.Length > 0;
            empty.IsVisible = items.Length == 0 && !remoteStatus.IsVisible;
            empty.Text = observeEnabled
                ? "No questions or SSH sign-ins need your attention."
                : "Enable Agent access (observe) in Settings to use the inbox.";
        }

        void SetRemoteStatus(string? text)
        {
            remoteStatus.Text = text;
            remoteStatus.IsVisible = text is not null;
        }

        void ReleaseEndpoint()
        {
            if (heldEndpoint is not { } endpoint) return;
            _muxPickerHeldHosts.Remove(endpoint);
            heldEndpoint = null;
            ScheduleRemoteMuxHostRelease();
        }

        Task RefreshAsync()
        {
            if (refreshTask is { IsCompleted: false } inFlight) return inFlight;

            refreshTask = ReadRowsAsync();
            return refreshTask;
        }

        async Task ReadRowsAsync()
        {
            if (dialogClosed.IsCancellationRequested || _teardownDone) return;
            if (!_settings.AgentAccessObserveEnabled || !IsMuxPersistenceActive || _muxHosts is not { } hosts)
            {
                timer.Stop();
                questions = [];
                SetRemoteStatus(null);
                Render();
                return;
            }

            refresh.IsEnabled = false;
            try
            {
                if (workspaces is null)
                {
                    MuxEndpointId preferred = ActiveInboxEndpoint();
                    IReadOnlyList<ContinueWorkChoice> saved = await Task.Run(ReadContinueWorkChoices);
                    if (dialogClosed.IsCancellationRequested || _teardownDone) return;

                    var endpoints = saved.Where(workspace => CanOpenContinueWorkWorkspace(workspace.Endpoint))
                        .GroupBy(workspace => workspace.Endpoint).ToArray();
                    var selected = endpoints.FirstOrDefault(endpoint => endpoint.Key == preferred)
                        ?? (endpoints.Length == 1 ? endpoints[0] : null);
                    workspaces = selected is null ? [] : selected.ToArray();
                    if (endpoints.Length > 1 && selected is null)
                        SetRemoteStatus("Open a saved SSH workspace to check that host for questions.");
                }

                if (workspaces.Count == 0) return;
                var workspace = workspaces[0];
                if (heldEndpoint is null)
                {
                    heldEndpoint = workspace.Endpoint;
                    _muxPickerHeldHosts.Add(workspace.Endpoint);
                    SetRemoteStatus("Checking the saved SSH workspace…");
                    Render();
                }

                MuxPickerHostListing listing = await CheckContinueWorkAsync(hosts, workspace, interactive: false);
                if (dialogClosed.IsCancellationRequested || _teardownDone) return;

                questions = [.. workspaces.SelectMany(choice => ContinueWorkWorkspace.BuildRows(choice.Sessions, listing)
                    .Select(row => row.PendingQuestion is { } question
                        ? new WorkspaceQuestionInboxRow(choice, row, question)
                        : null))
                    .OfType<WorkspaceQuestionInboxRow>().DistinctBy(item => item.Session.Id)];
                SetRemoteStatus(listing.Error is { } error
                    ? $"Could not check the saved SSH workspace. {MuxSessionPicker.Reason(error)}"
                    : null);
                if (listing.Error is null) timer.Start();
                else timer.Stop();
            }
            catch (Exception ex)
            {
                if (dialogClosed.IsCancellationRequested || _teardownDone) return;
                AppLogger.Log($"[MainWindow] Agent Inbox could not check the saved SSH workspace: {ex.Message}");
                questions = [];
                SetRemoteStatus("Could not check the saved SSH workspace.");
                timer.Stop();
            }
            finally
            {
                if (dialogClosed.IsCancellationRequested) ReleaseEndpoint();
                else if (!_teardownDone)
                {
                    refresh.IsEnabled = true;
                    Render();
                }
            }
        }

        async Task AcceptAsync(InboxRow? item)
        {
            if (item is null || dialogClosed.IsCancellationRequested || checkingQuestion) return;
            if (item is WorkspaceQuestionInboxRow question)
            {
                checkingQuestion = true;
                try
                {
                    if (refreshTask is { IsCompleted: false } inFlight) await inFlight;
                    if (dialogClosed.IsCancellationRequested || _teardownDone) return;
                    await RefreshAsync();
                    if (dialogClosed.IsCancellationRequested || _teardownDone || !_settings.AgentAccessObserveEnabled) return;

                    item = questions.FirstOrDefault(current => current.Workspace.Endpoint == question.Workspace.Endpoint &&
                        current.Session.Id == question.Session.Id && current.Question == question.Question);
                    if (item is null)
                    {
                        if (!remoteStatus.IsVisible) SetRemoteStatus("That question is no longer pending.");
                        Render();
                        return;
                    }
                }
                finally
                {
                    checkingQuestion = false;
                }
            }

            chosen = item;
            dialog.Close();
        }

        list.ItemTemplate = new FuncDataTemplate<InboxRow>((item, _) =>
        {
            var content = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = item.Heading, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = item.Detail, IsVisible = item.Detail.Length > 0, TextWrapping = TextWrapping.Wrap },
                },
            };
            if (item is not WorkspaceQuestionInboxRow question) return content;

            var openQuestion = new Button
            {
                Content = content,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(openQuestion, question.Heading);
            openQuestion.Click += async (_, _) => await AcceptAsync(question);
            return openQuestion;
        });
        list.SelectionChanged += (_, _) => focus.IsEnabled = list.SelectedItem is InboxRow;
        list.DoubleTapped += async (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.Content
                is SshSignInInboxRow signIn)
                await AcceptAsync(signIn);
        };
        focus.Click += async (_, _) => await AcceptAsync(list.SelectedItem as InboxRow);
        refresh.Click += async (_, _) => await RefreshAsync();
        close.Click += (_, _) => dialog.Close();
        dialog.Opened += async (_, _) => await RefreshAsync();
        timer.Tick += async (_, _) => await RefreshAsync();

        dialog.Content = new Border
        {
            Padding = new Thickness(16),
            Child = new DockPanel
            {
                LastChildFill = true,
                Children =
                {
                    new StackPanel
                    {
                        [DockPanel.DockProperty] = Dock.Bottom,
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Margin = new Thickness(0, 12, 0, 0),
                        Children = { refresh, close, focus },
                    },
                    remoteStatus,
                    new Grid { Children = { empty, list } },
                },
            },
        };

        Render();
        focus.IsEnabled = list.SelectedItem is InboxRow;
        _agentInboxDialog = dialog;
        try
        {
            await dialog.ShowDialog(this);
        }
        finally
        {
            dialogLifetime.Cancel();
            timer.Stop();
            if (refreshTask is not { IsCompleted: false }) ReleaseEndpoint();
            _agentInboxDialog = null;
        }

        if (_teardownDone) return;
        switch (chosen)
        {
            case SshSignInInboxRow signIn:
                FocusAgentInboxPane(signIn.Item.PaneId);
                break;
            case WorkspaceQuestionInboxRow question:
                FocusWorkspaceQuestion(question);
                break;
        }
    }

    private MuxEndpointId ActiveInboxEndpoint()
    {
        if (this.FindControl<TabControl>("Tabs")?.SelectedItem is TabItem tab &&
            _activePaneByTab.TryGetValue(tab, out var pane))
            return MuxEndpointId.Parse(pane.MuxEndpoint);

        return default;
    }

    private void FocusWorkspaceQuestion(WorkspaceQuestionInboxRow question)
    {
        if (!CanOpenContinueWorkWorkspace(question.Workspace.Endpoint))
        {
            EnqueueNotice("Agent Inbox", "This SSH profile is unavailable or no longer keeps remote sessions running.", prompted: true);
            return;
        }

        OpenContinueWorkWorkspace(question.Workspace, [question.Session]);
        var pane = AllPanes().FirstOrDefault(candidate => candidate.ContinueWorkSessionId == question.Session.Id &&
            MuxEndpointId.Parse(candidate.MuxEndpoint) == question.Workspace.Endpoint);
        if (pane is not null) FocusAgentInboxPane(pane.PaneId);
    }

    private static string InboxLocation(string group, string title)
    {
        group = RemoteOutputText.Quote(group).Trim();
        title = RemoteOutputText.Quote(title).Trim();
        if (title.Length == 0 || title == group) return group;
        return group.Length == 0 ? title : $"{group} · {title}";
    }

    private void FocusAgentInboxPane(Guid paneId)
    {
        var pane = AllPanes().FirstOrDefault(candidate => candidate.PaneId == paneId);
        if (pane is null || ResolveOwningTabForPane(pane) is not TabItem tab ||
            this.FindControl<TabControl>("Tabs") is not { } tabs)
            return;

        if (!ReferenceEquals(tab, tabs.SelectedItem)) LeaveFocusModeForNavigation();
        tabs.SelectedItem = tab;
        if (GetZoomedPaneIdForTab(tab) is Guid zoomed && zoomed != pane.PaneId)
        {
            ExitPaneZoom(tab, publishEvent: true, activate: false);
        }
        UpdateActivePane(pane);
        FocusPaneTerminal(pane, defer: true);
    }

    private static string DescribeInboxReason(AgentNeedsUserReason reason) => reason switch
    {
        AgentNeedsUserReason.HostKey => "Review SSH host key",
        AgentNeedsUserReason.ChangedHostKey => "SSH host key changed",
        AgentNeedsUserReason.Password => "SSH password required",
        AgentNeedsUserReason.Passphrase => "SSH key passphrase required",
        AgentNeedsUserReason.KeyboardInteractive => "SSH sign-in needs a response",
        _ => "SSH sign-in required",
    };
}
