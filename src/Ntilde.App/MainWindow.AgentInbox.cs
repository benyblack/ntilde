using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Ntilde.AgentHost;
using Ntilde.Shell.Mux.Remote;

namespace Ntilde;

public partial class MainWindow
{
    private Window? _agentInboxDialog;

    internal async Task ShowAgentInboxAsync()
    {
        if (_teardownDone) return;
        if (_agentInboxDialog is { } openDialog)
        {
            openDialog.Activate();
            return;
        }

        var dialog = CreateThemedDialogWindow("Agent Inbox", 560, 350, canResize: true);
        var list = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<AgentInboxItem>((item, _) =>
            {
                string title = RemoteOutputText.Quote(item.Title).Trim();
                string profile = RemoteOutputText.Quote(item.Profile).Trim();
                string location = title.Length == 0 || title == profile
                    ? profile
                    : profile.Length == 0 ? title : $"{profile} · {title}";
                return new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = DescribeInboxReason(item.Reason), FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = location, IsVisible = location.Length > 0, TextWrapping = TextWrapping.Wrap },
                    },
                };
            }),
        };
        AutomationProperties.SetName(list, "Agent Inbox items");
        var empty = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        var focus = new Button { Content = "Focus Pane", IsDefault = true };
        var refresh = new Button { Content = "Refresh" };
        var close = new Button { Content = "Close", IsCancel = true };
        AgentInboxItem? chosen = null;

        void Refresh()
        {
            bool observeEnabled = _settings.AgentAccessObserveEnabled;
            var items = AgentInbox.Read(AgentSessionRegistry.Instance,
                AllPanes().Select(pane => (pane.PaneId, pane.OpenedByAgent)), observeEnabled);
            Guid? selection = (list.SelectedItem as AgentInboxItem)?.PaneId;
            list.ItemsSource = items;
            list.SelectedItem = items.FirstOrDefault(item => item.PaneId == selection)
                ?? (items.Count > 0 ? items[0] : null);
            list.IsVisible = items.Count > 0;
            empty.IsVisible = items.Count == 0;
            empty.Text = observeEnabled
                ? "No SSH connections opened by an agent need your attention in this window."
                : "Enable Agent access (observe) in Settings to use the inbox.";
        }

        void Accept()
        {
            if (list.SelectedItem is not AgentInboxItem item) return;
            chosen = item;
            dialog.Close();
        }

        list.SelectionChanged += (_, _) => focus.IsEnabled = list.SelectedItem is AgentInboxItem;
        list.DoubleTapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null) Accept();
        };
        focus.Click += (_, _) => Accept();
        refresh.Click += (_, _) => Refresh();
        close.Click += (_, _) => dialog.Close();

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
                    new Grid { Children = { empty, list } },
                },
            },
        };

        Refresh();
        focus.IsEnabled = list.SelectedItem is AgentInboxItem;
        _agentInboxDialog = dialog;
        try
        {
            await dialog.ShowDialog(this);
        }
        finally
        {
            _agentInboxDialog = null;
        }

        if (chosen is not null && !_teardownDone)
            FocusAgentInboxPane(chosen.PaneId);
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
