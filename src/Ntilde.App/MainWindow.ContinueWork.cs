using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Ntilde.Mux;
using Ntilde.Pty;
using Ntilde.Shell;
using Ntilde.Shell.Mux;
using Ntilde.Shell.Mux.Remote;

namespace Ntilde;

public partial class MainWindow
{
    private bool _continueWorkOpen;

    private sealed record ContinueWorkChoice(
        string Name, NtildeSession Workspace, MuxEndpointId Endpoint, string Host, IReadOnlyList<SavedSshSession> Sessions);

    private enum ContinueWorkAction
    {
        Close,
        Refresh,
        Open,
    }

    private async Task ShowContinueWorkAsync()
    {
        const string title = "Continue Work";
        if (_teardownDone || _continueWorkOpen) return;

        if (!IsMuxPersistenceActive || _muxHosts is not { } hosts)
        {
            EnqueueNotice(title, "Set “Keep shells running when the window closes” to “Keep running” to use Continue Work.", prompted: true);
            return;
        }

        _continueWorkOpen = true;
        try
        {
            IReadOnlyList<ContinueWorkChoice> choices = await Task.Run(ReadContinueWorkChoices);
            if (_teardownDone) return;
            if (choices.Count == 0)
            {
                EnqueueNotice(title, "Open a persistent SSH session and use Workspace: Save Current to save it for Continue Work.", prompted: true);
                return;
            }

            ContinueWorkChoice? choice = await PickContinueWorkAsync(choices);
            if (choice is null || _teardownDone) return;

            _muxPickerHeldHosts.Add(choice.Endpoint);
            try
            {
                while (!_teardownDone)
                {
                    MuxPickerHostListing listing = await CheckContinueWorkWithNoticeAsync(hosts, choice);
                    if (_teardownDone) return;

                    IReadOnlyList<ContinueWorkSessionRow> rows = ContinueWorkWorkspace.BuildRows(choice.Sessions, listing);
                    ContinueWorkAction action = await ShowContinueWorkReportAsync(choice, listing, rows);
                    if (_teardownDone || action == ContinueWorkAction.Close) return;
                    if (action == ContinueWorkAction.Refresh) continue;

                    // A removed profile or disabled remote persistence must not turn an attach into plain SSH.
                    if (CanOpenContinueWorkWorkspace(choice.Endpoint))
                    {
                        OpenContinueWorkWorkspace(choice, rows);
                    }
                    else
                    {
                        EnqueueNotice(title, "This SSH profile is unavailable or no longer keeps remote sessions running.", prompted: true);
                    }
                    return;
                }
            }
            finally
            {
                _muxPickerHeldHosts.Remove(choice.Endpoint);
                ScheduleRemoteMuxHostRelease();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"[MainWindow] Continue Work failed: {ex.Message}");
            if (!_teardownDone) EnqueueNotice(title, "Could not check the saved workspace.", prompted: true);
        }
        finally
        {
            _continueWorkOpen = false;
        }
    }

    private IReadOnlyList<ContinueWorkChoice> ReadContinueWorkChoices()
    {
        Dictionary<Guid, string> hosts = PersistedRemoteMuxProfiles().ToDictionary(profile => profile.Id, profile => profile.Host);
        var choices = new List<ContinueWorkChoice>();
        foreach (string name in WorkspaceManager.ListWorkspaceNames())
        {
            if (WorkspaceManager.LoadWorkspaceForContinueWork(name) is not { } workspace) continue;
            foreach (var group in ContinueWorkWorkspace.GetSessions(workspace).GroupBy(session => session.Endpoint))
            {
                Guid profileId = group.Key.SshProfileId!.Value;
                string host = hosts.GetValueOrDefault(profileId) ?? "Unavailable SSH profile";
                choices.Add(new ContinueWorkChoice(name, workspace, group.Key, host, group.ToArray()));
            }
        }
        return choices;
    }

    private Task<MuxPickerHostListing> CheckContinueWorkAsync(
        MuxConnectionHosts hosts, ContinueWorkChoice choice, bool interactive = true) =>
        Task.Run(async () =>
        {
            if (MuxPreviousBuildLaunch.IsRestarting(choice.Endpoint))
                return new MuxPickerHostListing(choice.Endpoint, choice.Host, null, MuxPickerHostError.Restarting);

            if (_sshConnectionService.GetStoredProfile(choice.Endpoint.SshProfileId!.Value)
                    is not { MuxOptions.PersistRemoteSessions: true }
                || hosts.GetOrCreate(choice.Endpoint) is not { } host
                || host.GetClient(host.Policy.ConnectTimeout, interactive) is not { } client)
                return new MuxPickerHostListing(choice.Endpoint, choice.Host, null, MuxPickerHostError.ConnectionFailed);

            return await ListMuxSessionsForPickerAsync(choice.Endpoint, host, client).ConfigureAwait(false);
        });

    private async Task<MuxPickerHostListing> CheckContinueWorkWithNoticeAsync(MuxConnectionHosts hosts, ContinueWorkChoice choice)
    {
        if (hosts.TryGet(choice.Endpoint)?.CurrentClient is not null)
            return await CheckContinueWorkAsync(hosts, choice);

        string noticeKey = $"Continue Work\nconnecting\n{choice.Endpoint}";
        EnqueueNotice("Continue Work", $"Connecting to {RemoteOutputText.Quote(choice.Host)}…",
            key: noticeKey, untilDismissed: true, prompted: true);
        try
        {
            return await CheckContinueWorkAsync(hosts, choice);
        }
        finally
        {
            DismissNotice(noticeKey);
        }
    }

    private async Task<ContinueWorkChoice?> PickContinueWorkAsync(IReadOnlyList<ContinueWorkChoice> choices)
    {
        ContinueWorkChoice? picked = null;
        var dialog = CreateThemedDialogWindow("Continue Work", 600, 340, canResize: true);
        var list = new ListBox
        {
            ItemsSource = choices.Select(choice => $"{RemoteOutputText.Quote(choice.Name)} · {RemoteOutputText.Quote(choice.Host)}").ToArray(),
            SelectedIndex = 0,
        };
        AutomationProperties.SetName(list, "Saved SSH workspaces");
        var check = new Button { Content = "Check sessions", IsDefault = true, MinWidth = 110 };
        var close = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84 };
        check.Click += (_, _) => Accept();
        list.DoubleTapped += (_, _) => Accept();
        close.Click += (_, _) => dialog.Close();

        dialog.Content = ContinueWorkDialogContent(
            new TextBlock
            {
                Text = "Checking a workspace connects to its SSH host and may start its multiplexer.",
                TextWrapping = TextWrapping.Wrap,
            }, list, close, check);

        await dialog.ShowDialog(this);
        return picked;

        void Accept()
        {
            if (list.SelectedIndex < 0) return;
            picked = choices[list.SelectedIndex];
            dialog.Close();
        }
    }

    private async Task<ContinueWorkAction> ShowContinueWorkReportAsync(
        ContinueWorkChoice choice, MuxPickerHostListing listing, IReadOnlyList<ContinueWorkSessionRow> rows)
    {
        ContinueWorkAction action = ContinueWorkAction.Close;
        var dialog = CreateThemedDialogWindow("Continue Work", 680, 460, canResize: true);
        var heading = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock
                {
                    Text = RemoteOutputText.Quote(choice.Name),
                    FontSize = 17,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock
                {
                    Text = listing.Error is { } error
                        ? $"{RemoteOutputText.Quote(listing.HostDisplayName)} · {MuxSessionPicker.Reason(error)}"
                        : RemoteOutputText.Quote(listing.HostDisplayName),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };

        var list = new StackPanel { Spacing = 5 };
        foreach (ContinueWorkSessionRow row in rows)
        {
            var card = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
            var session = new StackPanel { Spacing = 2 };
            session.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(row.Title) ? "SSH session" : row.Title,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (row.WorkingDirectory is { } cwd)
            {
                session.Children.Add(new TextBlock { Text = cwd, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            }

            card.Children.Add(session);
            var state = new TextBlock
            {
                Text = row.State,
                MaxWidth = 220,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(state, 1);
            card.Children.Add(state);
            list.Children.Add(new Border
            {
                Child = card,
                Padding = new Thickness(12, 9),
                CornerRadius = new CornerRadius(8),
            });
        }

        var close = new Button { Content = "Close", IsCancel = true, MinWidth = 84 };
        var refresh = new Button { Content = "Refresh", MinWidth = 84 };
        bool canOpen = rows.Any(row => row.CanOpen);
        var open = new Button { Content = "Open Workspace", IsDefault = canOpen, IsEnabled = canOpen, MinWidth = 140 };
        close.Click += (_, _) => dialog.Close();
        refresh.Click += (_, _) =>
        {
            action = ContinueWorkAction.Refresh;
            dialog.Close();
        };
        open.Click += (_, _) =>
        {
            action = ContinueWorkAction.Open;
            dialog.Close();
        };
        dialog.Content = ContinueWorkDialogContent(heading, new ScrollViewer { Content = list }, close, refresh, open);

        await dialog.ShowDialog(this);
        return action;
    }

    private static Border ContinueWorkDialogContent(Control heading, Control body, params Button[] buttons)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 16 };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        foreach (Button button in buttons) footer.Children.Add(button);
        Grid.SetRow(body, 1);
        Grid.SetRow(footer, 2);
        grid.Children.Add(heading);
        grid.Children.Add(body);
        grid.Children.Add(footer);
        return new Border { Padding = new Thickness(16), Child = grid };
    }

    private bool CanOpenContinueWorkWorkspace(MuxEndpointId endpoint) =>
        IsMuxPersistenceActive && endpoint.SshProfileId is Guid profileId &&
        _sshConnectionService.GetStoredProfile(profileId) is { MuxOptions.PersistRemoteSessions: true } &&
        _sshConnectionService.GetConnectionProfile(profileId) is not null;

    private void OpenContinueWorkWorkspace(ContinueWorkChoice choice, IReadOnlyList<ContinueWorkSessionRow> rows)
    {
        if (this.FindControl<TabControl>("Tabs") is not { } tabs) return;

        var recoverable = rows.Where(row => row.CanOpen).Select(row => row.Id).ToHashSet();
        var alreadyOpen = new List<Guid>();
        foreach (var pane in AllPanes())
        {
            if (MuxEndpointId.Parse(pane.MuxEndpoint) != choice.Endpoint ||
                pane.ContinueWorkSessionId is not Guid id || !recoverable.Remove(id))
                continue;

            alreadyOpen.Add(id);
            pane.ReattachForContinueWork(id);
        }

        var added = ContinueWorkWorkspace.BuildTabs(choice.Workspace, choice.Endpoint, recoverable)
            .Select(tab => SessionManager.CreateRestoredTabItem(tab, _settings))
            .OfType<TabItem>()
            .ToArray();

        if (added.Length == 0)
        {
            if (alreadyOpen.Count > 0) FocusPaneShowingMuxSession(choice.Endpoint, alreadyOpen[0]);
            return;
        }

        LeaveFocusModeForNavigation();
        foreach (TabItem tab in added) tabs.Items.Add(tab);
        InitializeTabsFromSessions(added);
        tabs.SelectedItem = added[0];
        RefreshAfterTabsFromSessions(tabs);
        SetupCommandPalette();
    }
}
