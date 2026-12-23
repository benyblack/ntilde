using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Ntilde.Arena;
using Ntilde.Shell;
using Ntilde.Tests.Controls;
using Ntilde.Views.Arena;
using Xunit;

namespace Ntilde.Tests.Core;

public sealed class AgentArenaWindowTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepositoryRootRecognizesBothGitDirectoriesAndGitWorktreeFiles(bool linkedWorktree)
    {
        DirectoryInfo repository = Directory.CreateTempSubdirectory("arena-root-test-");
        try
        {
            string dotGit = Path.Combine(repository.FullName, ".git");
            if (linkedWorktree)
                File.WriteAllText(dotGit, "gitdir: ../parent/.git/worktrees/arena");
            else
                Directory.CreateDirectory(dotGit);
            DirectoryInfo nested = repository.CreateSubdirectory(Path.Combine("src", "component"));

            Assert.Equal(repository.FullName, AgentArenaWindow.FindRepositoryRoot(nested.FullName));
            Assert.Null(AgentArenaWindow.FindRepositoryRoot("relative/path"));
        }
        finally
        {
            repository.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task StartingAndCancelingABlindRunUsesAnonymousProgressAndReturnsToSetup()
    {
        var started = new TaskCompletionSource<(ArenaRequest Request, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<ArenaReview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var arena = new AgentArenaWindow(null, (request, progress, token) =>
        {
            started.SetResult((request, token));
            return pending.Task;
        });
        var setup = arena.FindControl<ScrollViewer>("SetupPane")!;
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setup.PropertyChanged += (_, e) =>
        {
            if (e.Property == Control.IsVisibleProperty && setup.IsVisible) shown.TrySetResult();
        };
        try
        {
            arena.Show();
            FillSetup(arena);
            Click(arena.FindControl<Button>("StartButton")!);

            var (request, token) = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(request.Blind);
            Assert.Null(request.RefereeDirectory);
            Assert.Equal([ArenaAgent.ClaudeCode, ArenaAgent.Codex], request.Agents);
            Assert.Equal(TimeSpan.FromMinutes(10), request.Timeout);
            Assert.False(setup.IsVisible);
            Assert.Equal(["Patch A  ·  Waiting", "Patch B  ·  Waiting"],
                arena.FindControl<StackPanel>("LiveParticipants")!.Children.Select(card =>
                    Assert.IsType<TextBlock>(Assert.IsType<Border>(card).Child).Text));

            Click(arena.FindControl<Button>("CancelRunButton")!);
            Assert.True(token.IsCancellationRequested);
            pending.SetCanceled(token);
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Arena canceled.", arena.FindControl<TextBlock>("MessageText")!.Text);
        }
        finally
        {
            pending.TrySetCanceled();
            arena.Close();
        }
    }

    [AvaloniaFact]
    public async Task ClosingAnActiveRunWaitsForCleanup()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource<ArenaReview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arena = new AgentArenaWindow(null, (_, _, token) =>
        {
            started.SetResult(token);
            return cleanup.Task;
        });
        arena.Closed += (_, _) => closed.SetResult();
        var confirmation = arena.FindControl<Border>("ConfirmationPane")!;
        var confirm = arena.FindControl<Button>("ConfirmButton")!;
        try
        {
            arena.Show();
            FillSetup(arena);
            Click(arena.FindControl<Button>("StartButton")!);
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            arena.Close();
            Assert.True(confirmation.IsVisible);
            Assert.False(token.IsCancellationRequested);
            Click(confirm);

            Assert.True(token.IsCancellationRequested);
            Assert.True(arena.IsVisible);
            Assert.False(closed.Task.IsCompleted);
            arena.Close();
            Assert.False(confirmation.IsVisible);
            Assert.True(arena.IsVisible);

            cleanup.SetCanceled(token);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(arena.IsVisible);
        }
        finally
        {
            cleanup.TrySetCanceled();
            if (arena.IsVisible)
            {
                arena.Close();
                if (confirmation.IsVisible) Click(confirm);
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OwnerCloseAndAppQuitWaitForArenaOperation(bool quitApplication, bool applying)
    {
        using var appData = new TestAppDataRoot();
        var owner = TestMainWindowFactory.Create(AppServices.BuildForDesigner() with
        {
            SessionFactory = new RecordingSessionFactory(new FakeTerminalSession()),
        });
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new ArenaReview(Path.GetTempPath(), "test-revision",
            [new Submission("A", ArenaAgent.Codex, new GitPatch("+ change\n", ""), null)], [], blind: false);
        var arena = new AgentArenaWindow(null, async (_, _, token) =>
        {
            if (!applying)
            {
                started.SetResult(token);
                await finish.Task;
                token.ThrowIfCancellationRequested();
            }
            return review;
        }, (_, _, token) =>
        {
            started.SetResult(token);
            return finish.Task; // Simulates a Git write that must finish after cancellation.
        });

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Closed += (_, _) => closed.SetResult();
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewPane = arena.FindControl<Grid>("ReviewPane")!;
        reviewPane.PropertyChanged += (_, e) =>
        {
            if (e.Property == Control.IsVisibleProperty && reviewPane.IsVisible) shown.TrySetResult();
        };
        int quitCalls = 0;
        try
        {
            owner.Show();
            owner.ShowOwnedAgentArena(arena);
            FillSetup(arena);
            Click(arena.FindControl<Button>("StartButton")!);
            if (applying)
            {
                await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
                arena.FindControl<ListBox>("CandidateList")!.SelectedIndex = 0;
                Click(arena.FindControl<Button>("ChooseButton")!);
                Click(arena.FindControl<Button>("ApplyButton")!);
                Click(arena.FindControl<Button>("ConfirmButton")!);
            }
            CancellationToken token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(App.HoldShutdownForWindow(owner, isOSShutdown: true, Quit));
            Assert.False(token.IsCancellationRequested);
            RequestClose();
            RequestClose();
            Assert.True(token.IsCancellationRequested);
            Assert.True(owner.IsVisible);
            Assert.True(arena.IsVisible);
            Assert.False(arena.FindControl<Border>("ConfirmationPane")!.IsVisible);
            Assert.Equal(0, quitCalls);

            finish.SetResult();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(arena.IsVisible);
            Assert.Equal(quitApplication ? 1 : 0, quitCalls);
        }
        finally
        {
            finish.TrySetResult();
            TestMainWindowFactory.DisposeCreatedWindows();
        }

        void RequestClose()
        {
            if (quitApplication) Assert.True(App.HoldShutdownForWindow(owner, isOSShutdown: false, Quit));
            else owner.Close();
        }

        void Quit()
        {
            quitCalls++;
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task BlindReviewShowsOutcomesBeforeIdentityAndRequiresConfirmationToApply()
    {
        const string output = "test output with provider and worktree path";
        const string refereeOutput = "referee output with a hidden test name";
        const string error = "raw participant failure";
        string repository = Path.GetTempPath();
        var review = new ArenaReview(repository, "test-revision",
            [
                new Submission("A", ArenaAgent.Codex, new GitPatch("+ Codex change\n", "+ regression test\n"), null),
                new Submission("B", ArenaAgent.ClaudeCode, null, error),
                new Submission("C", ArenaAgent.OpenCode, null, null),
            ],
            [
                new ArenaCheck("Base", "A", "Pass", "baseline output"),
                new ArenaCheck("A", "Original", "Fail", output),
                new ArenaCheck("Base", "Referee", "Pass", "baseline referee output"),
                new ArenaCheck("A", "Referee", "Fail", refereeOutput),
                new ArenaCheck("B", "Referee", "Skipped", string.Empty),
                new ArenaCheck("C", "Referee", "Skipped", string.Empty),
            ], blind: true);
        ArenaRequest? submitted = null;
        var applying = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arena = new AgentArenaWindow(null, (request, _, _) =>
        {
            submitted = request;
            return Task.FromResult(review);
        }, (_, _, token) =>
        {
            applying.SetResult(token);
            return finish.Task;
        });
        arena.Closed += (_, _) => closed.SetResult();
        var reviewPane = arena.FindControl<Grid>("ReviewPane")!;
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reviewPane.PropertyChanged += (_, e) =>
        {
            if (e.Property == Control.IsVisibleProperty && reviewPane.IsVisible) shown.TrySetResult();
        };
        try
        {
            arena.Show();
            FillSetup(arena);
            arena.FindControl<CheckBox>("OpenCodeBox")!.IsChecked = true;
            var refereeFolder = arena.FindControl<TextBox>("RefereeFolderBox")!;
            var start = arena.FindControl<Button>("StartButton")!;
            refereeFolder.Text = "relative/referee";
            Click(start);
            Assert.Equal("Enter an absolute path to the referee test folder.",
                arena.FindControl<TextBlock>("MessageText")!.Text);
            Assert.Null(submitted);

            string refereeDirectory = Path.Combine(Path.GetTempPath(), "arena-referee");
            refereeFolder.Text = $" {refereeDirectory} ";
            Click(start);
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(refereeDirectory, Assert.IsType<ArenaRequest>(submitted).RefereeDirectory);

            var candidates = arena.FindControl<ListBox>("CandidateList")!;
            var detail = arena.FindControl<TextBox>("DetailBox")!;
            var choose = arena.FindControl<Button>("ChooseButton")!;
            var apply = arena.FindControl<Button>("ApplyButton")!;
            Assert.Equal(["Patch A", "Patch B", "Patch C"], candidates.Items.Cast<string>());
            var baselineHint = arena.FindControl<TextBlock>("BaselineHint")!;
            Assert.True(baselineHint.IsVisible);
            Assert.Contains("The baseline passed the referee tests.", baselineHint.Text!, StringComparison.Ordinal);
            Assert.Contains("The baseline passed with tests from Patch A.", baselineHint.Text!, StringComparison.Ordinal);
            var matrix = arena.FindControl<Grid>("Matrix")!;
            Assert.Equal(6, matrix.ColumnDefinitions.Count);
            var refereeHeader = Assert.Single(matrix.Children.OfType<TextBlock>(), label => label.Text == "Referee");
            int refereeColumn = Grid.GetColumn(refereeHeader);
            Assert.Equal(4, matrix.Children.OfType<Button>().Count(button => Grid.GetColumn(button) == refereeColumn));

            candidates.SelectedIndex = 1;
            Assert.False(choose.IsVisible);
            Assert.DoesNotContain(error, detail.Text!, StringComparison.Ordinal);
            candidates.SelectedIndex = 0;
            Assert.Contains("[hidden] change", detail.Text!, StringComparison.Ordinal);
            Assert.DoesNotContain("Codex", detail.Text!, StringComparison.Ordinal);
            Click(FindCheck(arena, "Patch A, Original tests: Fail"));
            Assert.Contains("Fail", detail.Text!, StringComparison.Ordinal);
            Assert.DoesNotContain(output, detail.Text!, StringComparison.Ordinal);
            Click(FindCheck(arena, "Patch A, Referee: Fail"));
            Assert.Contains("Fail", detail.Text!, StringComparison.Ordinal);
            Assert.DoesNotContain(refereeOutput, detail.Text!, StringComparison.Ordinal);
            Assert.False(apply.IsVisible);

            Click(choose);
            Assert.Equal("A", review.Choice);
            Assert.Equal(["Patch A · Codex", "Patch B · Claude Code", "Patch C · OpenCode"],
                candidates.Items.Cast<string>());
            Assert.Contains("Codex change", detail.Text!, StringComparison.Ordinal);
            Click(FindCheck(arena, "Patch A, Original tests: Fail"));
            Assert.Contains(output, detail.Text!, StringComparison.Ordinal);
            Click(FindCheck(arena, "Patch A, Referee: Fail"));
            Assert.Contains(refereeOutput, detail.Text!, StringComparison.Ordinal);

            Click(apply);
            Assert.True(arena.FindControl<Border>("ConfirmationPane")!.IsVisible);
            string confirmation = arena.FindControl<TextBlock>("ConfirmationText")!.Text!;
            Assert.Contains(repository.Trim(), confirmation, StringComparison.Ordinal);
            Assert.Contains("Original tests: Fail", confirmation, StringComparison.Ordinal);
            Assert.Contains("Referee: Fail", confirmation, StringComparison.Ordinal);
            Click(arena.FindControl<Button>("DismissConfirmationButton")!);
            Assert.False(arena.FindControl<Border>("ConfirmationPane")!.IsVisible);
            Assert.True(apply.IsEnabled);

            Click(apply);
            Click(arena.FindControl<Button>("ConfirmButton")!);
            var token = await applying.Task.WaitAsync(TimeSpan.FromSeconds(5));
            arena.Close();
            Assert.True(arena.IsVisible);
            Assert.False(token.IsCancellationRequested);
            finish.SetResult();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(arena.IsVisible);
        }
        finally
        {
            finish.TrySetResult();
            if (arena.IsVisible) arena.Close();
            if (arena.IsVisible) Click(arena.FindControl<Button>("ConfirmButton")!);
        }
    }

    internal static void FillSetup(AgentArenaWindow arena)
    {
        arena.FindControl<TextBox>("RepositoryBox")!.Text = Path.GetTempPath();
        arena.FindControl<TextBox>("TaskBox")!.Text = "Fix empty results";
        arena.FindControl<TextBox>("TestFolderBox")!.Text = "tests";
        arena.FindControl<TextBox>("TestCommandBox")!.Text = "run tests";
        arena.FindControl<CheckBox>("OpenCodeBox")!.IsChecked = false;
    }

    private static Button FindCheck(AgentArenaWindow arena, string name) =>
        Assert.Single(arena.FindControl<Grid>("Matrix")!.Children.OfType<Button>(),
            button => AutomationProperties.GetName(button) == name);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
