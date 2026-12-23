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
    public async Task Hidden_referee_tests_use_the_preflight_snapshot_only_in_the_referee_column()
    {
        await using var repo = await TestRepository.CreateAsync();
        const string relativePath = "referee/private-axis";
        const string evidence = "private referee evidence";
        const string originalSuite = "XY\n" + evidence + "\n";
        const string replacementSuite = "Y\nchanged after agents started\n";
        var refereeDirectory = repo.Original + "-referee";
        var refereeFile = Path.Combine(refereeDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(refereeFile)!);
        await File.WriteAllTextAsync(refereeFile, originalSuite, repo.Token);
        var refereeBlob = (await repo.GitAsync(repo.Original, "hash-object", "--no-filters", "--", refereeFile)).Trim();

        var runner = new Proposals((agent, directory) =>
        {
            Assert.Empty(Directory.EnumerateFiles(directory, "private-axis", SearchOption.AllDirectories));
            if (agent == ArenaAgent.OpenCode)
                File.WriteAllText(refereeFile, replacementSuite);
        });
        var testCommand = OperatingSystem.IsWindows()
            ? """
              Write-Output 'résultat ✓'
              if (!(Test-Path candidate-tests/existing.txt)) { exit 2 }
              if ((Get-Content candidate-tests/existing.txt -Raw).Trim() -ne 'base test') { exit 2 }
              $nestedTest = Get-ChildItem 'candidate-tests/*/*' -File -ErrorAction SilentlyContinue
              if ($nestedTest) {
                  if (Test-Path candidate-tests/axis) { exit 3 }
                  $checks = Get-Content $nestedTest.FullName
                  Write-Output $checks
                  if (!(Get-Content source.txt -Raw).StartsWith("$($checks[0]) ")) { exit 1 }
              }
              """
            : """
              echo 'résultat ✓'
              test "$(cat candidate-tests/existing.txt)" = 'base test' || exit 2
              set -- candidate-tests/*/*
              if test -f "$1"; then
                  test ! -f candidate-tests/axis || exit 3
                  cat "$1"
                  grep -F -q "$(head -n 1 "$1") " source.txt || exit 1
              fi
              """;
        var request = Request(repo);
        request = request with
        {
            RefereeDirectory = refereeDirectory,
            TestCommand = testCommand.ReplaceLineEndings("\n") + "\n" + request.TestCommand
        };
        var progress = new Events();
        var review = await new ArenaCoordinator(runner).RunAsync(request, progress, repo.Token);

        Assert.All(runner.Prompts, prompt =>
        {
            Assert.DoesNotContain(refereeDirectory, prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("private-axis", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain(evidence, prompt, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(progress.Items, item => item.Status.Contains(evidence, StringComparison.Ordinal));
        Assert.True(review.IsBlind);
        Assert.Equal(20, review.Checks.Count);
        Assert.All(review.Checks.GroupBy(check => check.Target),
            row => Assert.Equal("Referee", row.Last().Suite));
        var refereeChecks = review.Checks.Where(check => check.Suite == "Referee").ToArray();
        Assert.Equal(4, refereeChecks.Length);
        Assert.All(refereeChecks, check => Assert.DoesNotContain(evidence, check.Details, StringComparison.Ordinal));
        Assert.Equal("Fail", Assert.Single(refereeChecks, check => check.Target == "Base").Outcome);
        var winner = Assert.Single(refereeChecks, check => check.Outcome == "Pass").Target;

        review.Reveal(winner);
        Assert.All(review.Checks, check => Assert.Contains("résultat ✓", check.Details, StringComparison.Ordinal));
        Assert.Equal(ArenaAgent.OpenCode, Assert.Single(review.Candidates, candidate => candidate.Label == winner).Agent);
        Assert.All(review.Checks.Where(check => check.Suite == "Referee"), check =>
        {
            Assert.Contains(evidence, check.Details, StringComparison.Ordinal);
            Assert.Equal(check.Target == winner ? "Pass" : "Fail", check.Outcome);
        });
        Assert.All(review.Checks.Where(check => check.Suite != "Referee"), check =>
        {
            Assert.DoesNotContain(evidence, check.Details, StringComparison.Ordinal);
            Assert.Contains("private logs", check.Details, StringComparison.Ordinal);
        });
        Assert.All(review.Checks.Where(check => check.Suite == "Original"), check => Assert.Equal("Pass", check.Outcome));
        Assert.All(review.Candidates, candidate =>
            Assert.DoesNotContain(relativePath, candidate.Diff, StringComparison.Ordinal));
        Assert.Equal(repo.Head, await GitWorkspace.GetCleanHeadAsync(repo.Original, repo.Token));
        Assert.Equal(replacementSuite, await File.ReadAllTextAsync(refereeFile, repo.Token));
        var objects = await repo.GitAsync(repo.Original, "cat-file", "--batch-all-objects", "--batch-check=%(objectname)");
        Assert.DoesNotContain(refereeBlob, objects, StringComparison.Ordinal);

        await review.ApplyAsync(winner, repo.Token);
        Assert.Equal("XY\n", await File.ReadAllTextAsync(Path.Combine(repo.Original, "candidate-tests", "axis"), repo.Token));
        Assert.False(File.Exists(Path.Combine(repo.Original, "candidate-tests", relativePath)));
    }

    [Fact]
    public async Task A_failed_agent_or_a_missing_test_is_not_a_pass()
    {
        await using var repo = await TestRepository.CreateAsync();
        var refereeDirectory = Directory.CreateDirectory(repo.Original + "-referee").FullName;
        await File.WriteAllTextAsync(Path.Combine(refereeDirectory, "private.txt"), "referee\n", repo.Token);
        var request = Request(repo) with
        {
            Agents = [ArenaAgent.Codex, ArenaAgent.ClaudeCode],
            Blind = false,
            RefereeDirectory = refereeDirectory
        };
        var review = await new ArenaCoordinator(new PartialRunner()).RunAsync(request, null, repo.Token);
        Assert.Equal("Codex unavailable", review.Candidates[0].Error);
        Assert.False(review.Candidates[0].CanApply);
        Assert.True(review.Candidates[1].CanApply);
        Assert.NotNull(review.Candidates[1].Error);
        Assert.All(review.Checks.Where(c => c.Target == "A" || c.Suite is "A" or "B"),
            c => Assert.Equal("N/A", c.Outcome));
        Assert.Equal("Pass", review.Checks.Single(c => c.Target == "B" && c.Suite == "Referee").Outcome);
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
        await Assert.ThrowsAsync<ArenaSetupException>(() =>
            coordinator.RunAsync(Request(repo) with { RefereeDirectory = repo.Original + "-missing-referee" }, null, repo.Token));
        Directory.CreateDirectory(Path.Combine(repo.Original, "empty-tests"));
        var missing = await Assert.ThrowsAsync<ArenaSetupException>(() =>
            coordinator.RunAsync(Request(repo) with { TestDirectory = "empty-tests" }, null, repo.Token));
        Assert.Contains("tracked", missing.Message, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(repo.Original, "source.txt"), "unsaved", repo.Token);
        await Assert.ThrowsAsync<ArenaSetupException>(() => coordinator.RunAsync(Request(repo), null, repo.Token));
        Assert.Empty(runner.Directories);
    }

    private sealed class Events : IProgress<ArenaProgress>
    {
        public ConcurrentBag<ArenaProgress> Items { get; } = [];
        public void Report(ArenaProgress value) => Items.Add(value);
    }

    private sealed class Proposals(Action<ArenaAgent, string>? inspect = null) : IArenaAgentRunner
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
            inspect?.Invoke(agent, directory);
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
