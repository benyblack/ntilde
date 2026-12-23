using System.Collections.Concurrent;
using TestRepository = Ntilde.Arena.Tests.GitWorkspaceTests.TestRepository;

namespace Ntilde.Arena.Tests;

public sealed class ArenaCoordinatorTests
{
    // All contributors add the SAME test filename. A shared evaluation directory would
    // either collide with an earlier test or leak a previous implementation.
    private static ArenaRequest Request(TestRepository repo) => new(repo.Original, "Handle both axes.",
        [ArenaAgent.ClaudeCode, ArenaAgent.Codex, ArenaAgent.OpenCode], "candidate-tests",
        OperatingSystem.IsWindows()
            ? "Write-Output 'private logs'; if ((Test-Path candidate-tests/axis) -and " +
              "!(Get-Content source.txt -Raw).Contains((Get-Content candidate-tests/axis -Raw).Trim())) { exit 1 }"
            : "echo 'private logs'; test ! -f candidate-tests/axis || grep -F -f candidate-tests/axis source.txt",
        TimeSpan.FromMinutes(1), true);

    [Fact]
    public async Task Blind_cross_testing_compares_each_patch_on_a_clean_base_and_applies_only_the_reviewed_choice()
    {
        await using var repo = await TestRepository.CreateAsync();
        var runner = new Proposals();
        var progress = new Events();
        var review = await new ArenaCoordinator(runner).RunAsync(Request(repo), progress, repo.Token);

        Assert.Single(runner.Prompts.Distinct());
        Assert.Equal(3, runner.Directories.Distinct().Count());
        Assert.All(runner.Directories, path => Assert.False(Directory.Exists(path)));
        Assert.Single((await repo.GitAsync(repo.Original, "worktree", "list", "--porcelain"))
            .Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.Equal(repo.Head, await GitWorkspace.GetCleanHeadAsync(repo.Original, repo.Token));
        Assert.True(review.IsBlind);
        Assert.Equal(16, review.Checks.Count);
        Assert.All(review.Checks, check => Assert.DoesNotContain("private logs", check.Details, StringComparison.Ordinal));
        Assert.All(review.Candidates, candidate =>
        {
            Assert.Null(candidate.Agent);
            Assert.True(candidate.CanApply, candidate.Error);
            Assert.Contains("[hidden]", candidate.Diff, StringComparison.Ordinal);
            foreach (var name in Enum.GetNames<ArenaAgent>())
            {
                Assert.DoesNotContain(name, candidate.Diff, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(progress.Items, p => p.Status.Contains(name, StringComparison.OrdinalIgnoreCase));
            }
        });

        var winner = Assert.Single(review.Candidates, candidate =>
            review.Checks.Where(check => check.Target == candidate.Label).All(check => check.Outcome == "Pass"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(winner.Label, repo.Token));
        review.Reveal(winner.Label);
        Assert.False(review.IsBlind);
        string Label(ArenaAgent agent) => review.Candidates.Single(c => c.Agent == agent).Label;
        string Result(string target, string suite) => review.Checks.Single(c => c.Target == target && c.Suite == suite).Outcome;
        var x = Label(ArenaAgent.ClaudeCode);
        var y = Label(ArenaAgent.Codex);
        var both = Label(ArenaAgent.OpenCode);
        Assert.Equal(winner.Label, both);
        Assert.Equal("Pass", Result("Base", "Original"));
        Assert.Equal("Fail", Result("Base", x));
        Assert.Equal("Fail", Result("Base", y));
        Assert.Equal("Pass", Result(x, x));
        Assert.Equal("Pass", Result(y, y));
        Assert.Equal("Fail", Result(x, y));
        Assert.Equal("Fail", Result(y, x));
        Assert.All(review.Checks, check => Assert.Contains("private logs", check.Details, StringComparison.Ordinal));
        review.Reveal(x);
        Assert.Equal(both, review.Choice);
        await review.ApplyAsync(both, repo.Token);
        Assert.Equal("XY OpenCode", (await File.ReadAllTextAsync(Path.Combine(repo.Original, "source.txt"), repo.Token)).Trim());
        Assert.Equal("XY", (await File.ReadAllTextAsync(Path.Combine(repo.Original, "candidate-tests/axis"), repo.Token)).Trim());
        Assert.Equal("", await repo.GitAsync(repo.Original, "diff", "--cached", "--name-only"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.ApplyAsync(x, repo.Token));
    }

    [Fact]
    public async Task A_failed_agent_or_a_missing_test_is_not_a_pass()
    {
        await using var repo = await TestRepository.CreateAsync();
        var request = Request(repo) with { Agents = [ArenaAgent.Codex, ArenaAgent.ClaudeCode], Blind = false };
        var review = await new ArenaCoordinator(new PartialRunner()).RunAsync(request, null, repo.Token);
        Assert.Equal("Codex unavailable", review.Candidates[0].Error);
        Assert.False(review.Candidates[0].CanApply);
        Assert.True(review.Candidates[1].CanApply);
        Assert.NotNull(review.Candidates[1].Error);
        Assert.All(review.Checks.Where(c => c.Target == "A" || c.Suite != "Original"), c => Assert.Equal("N/A", c.Outcome));
        Assert.Equal("Pass", review.Checks.Single(c => c.Target == "B" && c.Suite == "Original").Outcome);
    }

    [Fact]
    public async Task Missing_tools_are_actionable_without_voting_for_a_failed_candidate()
    {
        await using var repo = await TestRepository.CreateAsync();
        var emptyBin = Directory.CreateTempSubdirectory();
        try
        {
            var review = await new ArenaCoordinator(new CliAgentRunner(emptyBin.FullName))
                .RunAsync(Request(repo), null, repo.Token);
            Assert.False(review.IsBlind);
            Assert.Null(review.Choice);
            Assert.All(review.Candidates, candidate =>
            {
                Assert.NotNull(candidate.Agent);
                Assert.Contains("PATH", candidate.Error, StringComparison.Ordinal);
                Assert.False(candidate.CanApply);
            });
            Assert.Throws<ArgumentException>(() => review.Reveal("A"));
        }
        finally
        {
            emptyBin.Delete();
        }
    }

    [Fact]
    public async Task Cancellation_joins_agents_and_cleans_up_worktrees()
    {
        await using var repo = await TestRepository.CreateAsync();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(repo.Token);
        var runner = new BlockingRunner();
        var running = new ArenaCoordinator(runner).RunAsync(Request(repo), null, cancel.Token);
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), repo.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Single((await repo.GitAsync(repo.Original, "worktree", "list", "--porcelain"))
            .Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preflight_rejects_unsafe_or_missing_paths_and_a_dirty_repository_before_starting_any_agents()
    {
        await using var repo = await TestRepository.CreateAsync();
        var runner = new Proposals();
        var coordinator = new ArenaCoordinator(runner);
        foreach (var path in new[] { "../", ".", ".git", "/absolute", "missing", "candidate-tests/../candidate-tests" })
        {
            await Assert.ThrowsAsync<ArenaSetupException>(() =>
                coordinator.RunAsync(Request(repo) with { TestDirectory = path }, null, repo.Token));
        }
        await File.WriteAllTextAsync(Path.Combine(repo.Original, "source.txt"), "unsaved", repo.Token);
        await Assert.ThrowsAsync<ArenaSetupException>(() => coordinator.RunAsync(Request(repo), null, repo.Token));
        Assert.Empty(runner.Directories);
    }

    private sealed class Events : IProgress<ArenaProgress>
    {
        public ConcurrentBag<ArenaProgress> Items { get; } = [];
        public void Report(ArenaProgress value) => Items.Add(value);
    }

    private sealed class Proposals : IArenaAgentRunner
    {
        private readonly TaskCompletionSource _allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentBag<string> Directories { get; } = [];
        public ConcurrentBag<string> Prompts { get; } = [];

        public async Task RunAsync(ArenaAgent agent, string directory, string prompt, CancellationToken cancellationToken)
        {
            Directories.Add(directory);
            Prompts.Add(prompt);
            if (Directories.Count == 3) _allStarted.TrySetResult();
            await _allStarted.Task.WaitAsync(cancellationToken);
            var axis = agent switch { ArenaAgent.ClaudeCode => "X", ArenaAgent.Codex => "Y", _ => "XY" };
            await File.WriteAllTextAsync(Path.Combine(directory, "source.txt"), $"{axis} {agent}\n", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory, "candidate-tests/axis"), axis + "\n", cancellationToken);
        }
    }

    private sealed class PartialRunner : IArenaAgentRunner
    {
        public Task RunAsync(ArenaAgent agent, string directory, string prompt, CancellationToken cancellationToken)
        {
            if (agent == ArenaAgent.Codex) throw new InvalidOperationException("Codex unavailable");
            return File.WriteAllTextAsync(Path.Combine(directory, "source.txt"), "updated", cancellationToken);
        }
    }

    private sealed class BlockingRunner : IArenaAgentRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunAsync(ArenaAgent agent, string directory, string prompt, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
