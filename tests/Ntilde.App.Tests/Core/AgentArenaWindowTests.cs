using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Ntilde.Arena;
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
    public async Task BlindReviewShowsOutcomesBeforeIdentityAndRequiresConfirmationToApply()
    {
        const string output = "test output with provider and worktree path";
        const string error = "raw participant failure";
        string repository = Path.GetTempPath();
        var review = new ArenaReview(repository, "test-revision",
            [
                new Submission("A", ArenaAgent.Codex, new GitPatch("+ Codex change\n", "+ regression test\n"), null),
                new Submission("B", ArenaAgent.ClaudeCode, null, error),
            ],
            [
                new ArenaCheck("Base", "A", "Pass", "baseline output"),
                new ArenaCheck("A", "Original", "Fail", output),
            ], blind: true);
        var arena = new AgentArenaWindow(null, (_, _, _) => Task.FromResult(review));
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
            Click(arena.FindControl<Button>("StartButton")!);
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var candidates = arena.FindControl<ListBox>("CandidateList")!;
            var detail = arena.FindControl<TextBox>("DetailBox")!;
            var choose = arena.FindControl<Button>("ChooseButton")!;
            var apply = arena.FindControl<Button>("ApplyButton")!;
            Assert.Equal(["Patch A", "Patch B"], candidates.Items.Cast<string>());
            Assert.True(arena.FindControl<TextBlock>("BaselineHint")!.IsVisible);

            candidates.SelectedIndex = 1;
            Assert.False(choose.IsVisible);
            Assert.DoesNotContain(error, detail.Text!, StringComparison.Ordinal);
            candidates.SelectedIndex = 0;
            Assert.Contains("[hidden] change", detail.Text!, StringComparison.Ordinal);
            Assert.DoesNotContain("Codex", detail.Text!, StringComparison.Ordinal);
            Click(FindFailedCheck(arena));
            Assert.Contains("Fail", detail.Text!, StringComparison.Ordinal);
            Assert.DoesNotContain(output, detail.Text!, StringComparison.Ordinal);
            Assert.False(apply.IsVisible);

            Click(choose);
            Assert.Equal("A", review.Choice);
            Assert.Equal(["Patch A · Codex", "Patch B · Claude Code"], candidates.Items.Cast<string>());
            Assert.Contains("Codex change", detail.Text!, StringComparison.Ordinal);
            Click(FindFailedCheck(arena));
            Assert.Contains(output, detail.Text!, StringComparison.Ordinal);

            Click(apply);
            Assert.True(arena.FindControl<Border>("ConfirmationPane")!.IsVisible);
            string confirmation = arena.FindControl<TextBlock>("ConfirmationText")!.Text!;
            Assert.Contains(repository.Trim(), confirmation, StringComparison.Ordinal);
            Assert.Contains("Original tests: Fail", confirmation, StringComparison.Ordinal);
            Click(arena.FindControl<Button>("DismissConfirmationButton")!);
            Assert.False(arena.FindControl<Border>("ConfirmationPane")!.IsVisible);
            Assert.True(apply.IsEnabled);
        }
        finally
        {
            arena.Close();
            if (arena.IsVisible) Click(arena.FindControl<Button>("ConfirmButton")!);
        }
    }

    private static void FillSetup(AgentArenaWindow arena)
    {
        arena.FindControl<TextBox>("RepositoryBox")!.Text = Path.GetTempPath();
        arena.FindControl<TextBox>("TaskBox")!.Text = "Fix empty results";
        arena.FindControl<TextBox>("TestFolderBox")!.Text = "tests";
        arena.FindControl<TextBox>("TestCommandBox")!.Text = "run tests";
        arena.FindControl<CheckBox>("OpenCodeBox")!.IsChecked = false;
    }

    private static Button FindFailedCheck(AgentArenaWindow arena) =>
        Assert.Single(arena.FindControl<Grid>("Matrix")!.Children.OfType<Button>(),
            button => AutomationProperties.GetName(button) == "Patch A, Original tests: Fail");

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
