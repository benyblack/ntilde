using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Ntilde.Arena;
using Ntilde.Shell;
using Ntilde.Shell.Theming;

namespace Ntilde.Views.Arena;

internal sealed partial class AgentArenaWindow : Window
{
    private readonly Func<ArenaRequest, IProgress<ArenaProgress>?, CancellationToken, Task<ArenaReview>> _run;
    private readonly Func<ArenaReview, string, CancellationToken, Task> _apply;
    private readonly Dictionary<string, TextBlock> _liveStatus = new(StringComparer.Ordinal);
    private CancellationTokenSource? _operation;
    private TaskCompletionSource? _closeCompletion;
    private ArenaReview? _review;
    private Func<Task>? _confirmAction;
    private bool _canClose;
    private bool _closeAfterOperation;
    private bool _closed;
    private bool _applied;

    internal AgentArenaWindow(
        string? initialWorkingDirectory,
        Func<ArenaRequest, IProgress<ArenaProgress>?, CancellationToken, Task<ArenaReview>>? run = null,
        Func<ArenaReview, string, CancellationToken, Task>? apply = null)
    {
        InitializeComponent();
        ThemedWindowChrome.Apply(this);
        UiScale.FitWindow(this);
        _run = run ?? new ArenaCoordinator().RunAsync;
        _apply = apply ?? ((review, label, token) => review.ApplyAsync(label, token));
        string shell = OperatingSystem.IsWindows() ? "Windows PowerShell" : "/bin/sh";
        TestCommandHint.Text = $"Runs in {shell} from the repository root. The timeout applies to each agent and each test run.";

        Opened += async (_, _) => await LoadInitialRepositoryAsync(initialWorkingDirectory);
        Closing += OnArenaClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _operation?.Cancel();
        };
        BrowseButton.Click += async (_, _) =>
            await BrowseFolderAsync(RepositoryBox, "Select a local Git repository");
        BrowseRefereeButton.Click += async (_, _) =>
            await BrowseFolderAsync(RefereeFolderBox, "Select a folder containing referee tests");
        StartButton.Click += async (_, _) => await StartAsync();
        CancelRunButton.Click += (_, _) => CancelRun();
        CandidateList.SelectionChanged += (_, _) => ShowSelectedPatch();
        ReviewPane.SizeChanged += (_, e) => ComparisonCard.MaxHeight = Math.Max(100, e.NewSize.Height * 0.62);
        ShowPatchButton.Click += (_, _) => ShowSelectedPatch();
        ChooseButton.Click += (_, _) => ChoosePatch();
        ApplyButton.Click += (_, _) => ConfirmApply();
        EditButton.Click += (_, _) => ConfirmNewRun();
        DismissConfirmationButton.Click += (_, _) => ClearConfirmation();
        ConfirmButton.Click += async (_, _) =>
        {
            var action = _confirmAction;
            ClearConfirmation();
            if (action is not null) await action();
        };
        SetStage("setup");
    }

    private async Task LoadInitialRepositoryAsync(string? directory)
    {
        if (directory is null) return;
        // This lookup runs when the window opens, independently of any later competition.
        string? repository = await Task.Run(() => FindRepositoryRoot(directory), CancellationToken.None);
        if (!_closed && _operation is null && string.IsNullOrEmpty(RepositoryBox.Text))
            RepositoryBox.Text = repository;
    }

    internal static string? FindRepositoryRoot(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) return null;

        try
        {
            for (DirectoryInfo? path = new(directory); path is not null; path = path.Parent)
            {
                string dotGit = Path.Combine(path.FullName, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit)) return path.FullName;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private async Task BrowseFolderAsync(TextBox destination, string title)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
            });
            if (!_closed && _operation is null && SetupPane.IsVisible && folders.Count != 0 &&
                folders[0].TryGetLocalPath() is { } path)
                destination.Text = path;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"[Agent Arena] Folder picker failed: {ex.GetType().Name}");
            if (!_closed) ShowMessage("The folder picker could not open. Enter the folder path directly.");
        }
    }

    private async Task StartAsync()
    {
        if (_operation is not null || !SetupPane.IsVisible) return;
        ClearConfirmation();
        ShowMessage(null);

        if (ReadRequest() is not { } request) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _review = null;
        _applied = false;
        _liveStatus.Clear();
        LiveParticipants.Children.Clear();
        RunStatus.Text = "Preparing the run…";
        for (int index = 0; index < request.Agents.Count; index++)
            ShowProgress(new ArenaProgress(((char)('A' + index)).ToString(), "Waiting"));
        SetStage("running");

        var progress = new Progress<ArenaProgress>(update =>
        {
            if (!_closed && _operation == operation && !operation.IsCancellationRequested)
                ShowProgress(update);
        });

        try
        {
            ArenaReview review = await Task.Run(() => _run(request, progress, operation.Token), operation.Token);
            if (_closed) return;
            if (operation.IsCancellationRequested)
            {
                SetStage("setup");
                ShowMessage("Arena canceled.");
                return;
            }

            _review = review;
            SetStage("review");
            RenderReview(null);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (!_closed)
            {
                SetStage("setup");
                ShowMessage("Arena canceled.");
            }
        }
        catch (ArenaCleanupException ex)
        {
            // Owner close and update can dismiss the window, so keep recovery details in the log.
            AppLogger.Log($"[Agent Arena] {ex.Message}");
            if (!_closed)
            {
                if (_closeCompletion is null) _closeAfterOperation = false;
                SetStage("setup");
                ShowMessage(ex.Message);
            }
        }
        catch (ArenaSetupException ex)
        {
            if (!_closed)
            {
                SetStage("setup");
                ShowMessage(ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"[Agent Arena] Run failed: {ex.GetType().Name}");
            if (!_closed)
            {
                SetStage("setup");
                ShowMessage("The arena could not complete.");
            }
        }
        finally
        {
            FinishOperation();
        }
    }

    // Closing the owner or quitting discards the comparison without an extra confirmation.
    // The operation completes only after the coordinator removes its temporary worktrees, or
    // after Git finishes an adoption that has already started changing the working tree.
    internal Task CompleteOperationBeforeClosing()
    {
        if (_operation is null) return Task.CompletedTask;
        if (_closeCompletion is { } pending) return pending.Task;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closeCompletion = completion;
        _closeAfterOperation = true;
        ClearConfirmation();
        if (RunPane.IsVisible) CancelRun();
        else _operation.Cancel();
        return completion.Task;
    }

    private void FinishOperation()
    {
        _operation = null;
        try
        {
            if (_closed) return;
            if (_closeAfterOperation)
            {
                _canClose = true;
                Close();
            }
            else
            {
                ClearConfirmation();
                RefreshReviewActions();
            }
        }
        finally
        {
            _closeCompletion?.TrySetResult();
            _closeCompletion = null;
        }
    }

    private ArenaRequest? ReadRequest()
    {
        string repository = RepositoryBox.Text?.Trim() ?? string.Empty;
        string task = TaskBox.Text?.Trim() ?? string.Empty;
        string testFolder = TestFolderBox.Text?.Trim() ?? string.Empty;
        string testCommand = TestCommandBox.Text?.Trim() ?? string.Empty;
        string? refereeDirectory = RefereeFolderBox.Text?.Trim();
        var agents = new List<ArenaAgent>(3);
        if (ClaudeBox.IsChecked == true) agents.Add(ArenaAgent.ClaudeCode);
        if (CodexBox.IsChecked == true) agents.Add(ArenaAgent.Codex);
        if (OpenCodeBox.IsChecked == true) agents.Add(ArenaAgent.OpenCode);

        if (repository.Length == 0) return Invalid(RepositoryBox, "Enter a local Git repository path.");
        if (task.Length == 0) return Invalid(TaskBox, "Describe the task for the agents.");
        if (agents.Count < 2) return Invalid(ClaudeBox, "Select at least two agents to compare.");
        if (testFolder.Length == 0 || Path.IsPathRooted(testFolder))
            return Invalid(TestFolderBox, "Enter an existing test folder relative to the repository.");
        if (testCommand.Length == 0) return Invalid(TestCommandBox, "Enter the test command.");
        if (TimeoutBox.Value is not { } minutes || minutes < 1 || minutes > 120)
            return Invalid(TimeoutBox, "Enter a timeout between 1 and 120 minutes.");

        if (!string.IsNullOrEmpty(refereeDirectory) && !Path.IsPathFullyQualified(refereeDirectory))
            return Invalid(RefereeFolderBox, "Enter an absolute path to the referee test folder.");

        return new ArenaRequest(repository, task, agents, testFolder, testCommand,
            TimeSpan.FromMinutes((double)minutes), BlindBox.IsChecked == true,
            RefereeDirectory: string.IsNullOrEmpty(refereeDirectory) ? null : refereeDirectory);

        ArenaRequest? Invalid(Control field, string message)
        {
            ShowMessage(message);
            field.Focus();
            return null;
        }
    }

    private void ShowProgress(ArenaProgress update)
    {
        if (update.Label == "Arena")
        {
            RunStatus.Text = update.Status;
            return;
        }

        if (!_liveStatus.TryGetValue(update.Label, out var status))
        {
            status = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            _liveStatus.Add(update.Label, status);
            var card = new Border { Child = status };
            card.Classes.Add("card");
            LiveParticipants.Children.Add(card);
        }
        status.Text = $"Patch {update.Label}  ·  {update.Status}";
    }

    private void CancelRun()
    {
        if (_operation is null) return;
        CancelRunButton.IsEnabled = false;
        RunStatus.Text = "Canceling and removing temporary worktrees…";
        _operation.Cancel();
    }

    private void SetStage(string stage)
    {
        SetupPane.IsVisible = StartButton.IsVisible = stage == "setup";
        RunPane.IsVisible = CancelRunButton.IsVisible = stage == "running";
        ReviewPane.IsVisible = EditButton.IsVisible = stage == "review";
        CancelRunButton.IsEnabled = RunPane.IsVisible;
        StageDescription.Text = stage switch
        {
            "running" => "Agents and tests run in temporary Git worktrees.",
            "review" => "Compare test outcomes and inspect a patch before choosing it.",
            _ => "Run the same task in separate Git worktrees and compare the patches against shared tests.",
        };
        FooterHint.Text = stage switch
        {
            "running" => "You can keep working in the terminal during the run.",
            "setup" => "The repository must have a commit and a clean working tree.",
            _ => string.Empty,
        };
        RefreshReviewActions();
    }

    private void ShowMessage(string? text)
    {
        MessageText.Text = text;
        MessageText.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    private void AskForConfirmation(string message, string action, Func<Task> onConfirmed)
    {
        ConfirmationText.Text = message;
        ConfirmButton.Content = action;
        _confirmAction = onConfirmed;
        ActionBar.IsVisible = false;
        ConfirmationPane.IsVisible = true;
        DismissConfirmationButton.Focus();
    }

    private void ClearConfirmation()
    {
        _confirmAction = null;
        ConfirmationPane.IsVisible = false;
        ActionBar.IsVisible = true;
    }

    private void ConfirmNewRun()
    {
        if (_operation is not null) return;
        AskForConfirmation("Start over and discard this comparison?", "Discard comparison", () =>
        {
            _review = null;
            _applied = false;
            CandidateList.ItemsSource = null;
            DetailBox.Text = null;
            Matrix.Children.Clear();
            ShowMessage(null);
            SetStage("setup");
            return Task.CompletedTask;
        });
    }

    private void OnArenaClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_canClose || e.CloseReason != WindowCloseReason.WindowClosing ||
            (_operation is null && (_review is null || _applied))) return;
        e.Cancel = true;
        if (_closeAfterOperation) return;
        if (_operation is not null && !RunPane.IsVisible)
        {
            // Let the confirmed write finish. Keep the comparison open if it fails.
            _closeAfterOperation = true;
            return;
        }

        string message = _operation is null
            ? "Close the arena and discard this comparison?"
            : "Close the arena and cancel the current run?";
        AskForConfirmation(message, _operation is null ? "Discard and close" : "Cancel and close", () =>
        {
            if (_operation is not null)
            {
                _closeAfterOperation = true;
                CancelRun();
            }
            else
            {
                _canClose = true;
                Close();
            }
            return Task.CompletedTask;
        });
    }
}
