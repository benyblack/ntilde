using Xunit;

namespace Ntilde.Arena.Tests;

public sealed class GitWorkspaceTests
{
    [Fact]
    public async Task Capture_splits_the_final_worktree_and_preserves_the_participant_index()
    {
        await using var repo = await TestRepository.CreateAsync();
        var participant = await repo.AddWorktreeAsync("participant");
        await File.WriteAllTextAsync(Path.Combine(participant, "source.txt"), "committed\n", repo.Token);
        await repo.GitAsync(participant, "add", "source.txt");
        await repo.GitAsync(participant, "commit", "-m", "participant commit");
        await File.WriteAllTextAsync(Path.Combine(participant, "source.txt"), "staged\n", repo.Token);
        await repo.GitAsync(participant, "add", "source.txt");
        await File.WriteAllTextAsync(Path.Combine(participant, "source.txt"), "working tree\n", repo.Token);
        File.Delete(Path.Combine(participant, "obsolete.txt"));
        byte[] binary = [0, 255, 0, 13, 10, 123];
        await File.WriteAllBytesAsync(Path.Combine(participant, "added.bin"), binary, repo.Token);
        await File.WriteAllTextAsync(Path.Combine(participant, "candidate-tests", "participant.txt"), "new test\n", repo.Token);

        var changes = await GitWorkspace.CaptureAsync(participant, repo.Head, "candidate-tests", repo.Token);

        Assert.Contains("source.txt", changes.Implementation, StringComparison.Ordinal);
        Assert.DoesNotContain("candidate-tests", changes.Implementation, StringComparison.Ordinal);
        Assert.Contains("candidate-tests/participant.txt", changes.Tests, StringComparison.Ordinal);
        Assert.DoesNotContain("source.txt", changes.Tests, StringComparison.Ordinal);
        Assert.Equal("staged", (await repo.GitAsync(participant, "show", ":source.txt")).TrimEnd());
        Assert.Equal(repo.Head, await GitWorkspace.GetCleanHeadAsync(repo.Original, repo.Token));

        var evaluation = await repo.AddWorktreeAsync("evaluation");
        await GitWorkspace.ApplyAsync(evaluation, changes.Implementation, repo.Token);
        Assert.Equal("working tree", (await File.ReadAllTextAsync(Path.Combine(evaluation, "source.txt"), repo.Token)).TrimEnd());
        Assert.False(File.Exists(Path.Combine(evaluation, "obsolete.txt")));
        Assert.Equal(binary, await File.ReadAllBytesAsync(Path.Combine(evaluation, "added.bin"), repo.Token));
        Assert.False(File.Exists(Path.Combine(evaluation, "candidate-tests", "participant.txt")));

        await GitWorkspace.ApplyAsync(evaluation, changes.Tests, repo.Token);
        Assert.Equal("new test", (await File.ReadAllTextAsync(
            Path.Combine(evaluation, "candidate-tests", "participant.txt"), repo.Token)).TrimEnd());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capture_rejects_changes_to_existing_tests(bool delete)
    {
        await using var repo = await TestRepository.CreateAsync();
        var participant = await repo.AddWorktreeAsync("participant");
        var test = Path.Combine(participant, "candidate-tests", "existing.txt");
        if (delete)
            File.Delete(test);
        else
            await File.WriteAllTextAsync(test, "replacement\n", repo.Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GitWorkspace.CaptureAsync(participant, repo.Head, "candidate-tests", repo.Token));

        Assert.Contains("Existing tests must be preserved", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Capture_rejects_a_symlink_replacing_the_test_directory()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var repo = await TestRepository.CreateAsync();
        var participant = await repo.AddWorktreeAsync("participant");
        var testDirectory = Path.Combine(participant, "candidate-tests");
        Directory.Delete(testDirectory, recursive: true);
        Directory.CreateSymbolicLink(testDirectory, Path.Combine(repo.Original, "candidate-tests"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GitWorkspace.CaptureAsync(participant, repo.Head, "candidate-tests", repo.Token));

        Assert.Contains("symbolic link", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Capture_rejects_a_new_symlink_inside_the_test_directory()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var repo = await TestRepository.CreateAsync();
        var participant = await repo.AddWorktreeAsync("participant");
        File.CreateSymbolicLink(Path.Combine(participant, "candidate-tests", "outside.txt"),
            Path.Combine(repo.Original, "source.txt"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GitWorkspace.CaptureAsync(participant, repo.Head, "candidate-tests", repo.Token));

        Assert.Contains("cannot write symbolic links", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adoption_checks_cleanliness_and_head_before_writing_an_unstaged_patch()
    {
        await using var repo = await TestRepository.CreateAsync();
        var participant = await repo.AddWorktreeAsync("participant");
        await File.WriteAllTextAsync(Path.Combine(participant, "source.txt"), "winner\n", repo.Token);
        var changes = await GitWorkspace.CaptureAsync(participant, repo.Head, "candidate-tests", repo.Token);

        var userFile = Path.Combine(repo.Original, "untracked.txt");
        await File.WriteAllTextAsync(userFile, "user changes\n", repo.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GitWorkspace.AdoptAsync(repo.Original, repo.Head, changes.Implementation, repo.Token));
        Assert.Equal("user changes", (await File.ReadAllTextAsync(userFile, repo.Token)).TrimEnd());
        File.Delete(userFile);

        var moved = await repo.AddWorktreeAsync("moved");
        await repo.GitAsync(moved, "commit", "--allow-empty", "-m", "new head");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GitWorkspace.AdoptAsync(moved, repo.Head, changes.Implementation, repo.Token));
        Assert.Equal("base", (await File.ReadAllTextAsync(Path.Combine(moved, "source.txt"), repo.Token)).TrimEnd());

        await GitWorkspace.AdoptAsync(repo.Original, repo.Head, changes.Implementation, repo.Token);

        Assert.Equal("winner", (await File.ReadAllTextAsync(Path.Combine(repo.Original, "source.txt"), repo.Token)).TrimEnd());
        Assert.Equal("", await repo.GitAsync(repo.Original, "diff", "--cached", "--name-only"));
        Assert.Equal(repo.Head, (await repo.GitAsync(repo.Original, "rev-parse", "HEAD")).TrimEnd());
    }

    [Fact]
    public async Task Removal_unregisters_a_worktree_when_a_link_target_has_a_linked_parent()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var repo = await TestRepository.CreateAsync();
        string root = Path.GetDirectoryName(repo.Original)!;
        Directory.CreateDirectory(Path.Combine(root, "actual", "tmp"));
        string alias = Path.Combine(root, "alias");
        Directory.CreateSymbolicLink(alias, Path.Combine(root, "actual"));
        Directory.CreateSymbolicLink(Path.Combine(root, "outer"), Path.Combine(alias, "tmp"));
        var path = await repo.AddWorktreeAsync(Path.Combine("outer", "arena"));

        await GitWorkspace.RemoveAsync(repo.Original, path, repo.Token);

        Assert.False(Directory.Exists(path));
        Assert.Single((await repo.GitAsync(repo.Original, "worktree", "list", "--porcelain"))
            .Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removal_only_removes_worktrees_created_by_arena()
    {
        await using var repo = await TestRepository.CreateAsync();
        var arena = await repo.AddWorktreeAsync("arena");
        var external = arena + "-external";
        await repo.GitAsync(repo.Original, "worktree", "add", "--detach", "--", external, repo.Head);
        await File.WriteAllTextAsync(Path.Combine(external, "local.txt"), "outside Arena\n", repo.Token);
        await File.WriteAllTextAsync(Path.Combine(arena, "candidate.txt"), "inside Arena\n", repo.Token);

        await GitWorkspace.RemoveAsync(repo.Original, external, repo.Token);
        await GitWorkspace.RemoveAsync(repo.Original, arena, repo.Token);

        Assert.True(File.Exists(Path.Combine(external, "local.txt")));
        Assert.False(Directory.Exists(arena));
        var worktrees = await repo.GitAsync(repo.Original, "worktree", "list", "--porcelain");
        Assert.DoesNotContain("/arena\n", worktrees, StringComparison.Ordinal);
        Assert.True(Directory.Exists(repo.Original));
    }

    [Fact]
    public async Task Cancellation_during_checkout_cannot_leave_an_initializing_worktree()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var repo = await TestRepository.CreateAsync();
        // A checkout filter gives us a signal from inside Git, before it finishes writing files.
        await File.WriteAllTextAsync(Path.Combine(repo.Original, ".git", "info", "attributes"),
            "source.txt filter=arena-wait\n", repo.Token);
        await repo.GitAsync(repo.Original, "config", "filter.arena-wait.smudge",
            "touch checkout-started && sleep 60 && cat");
        var path = repo.Original + "-cancel";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(repo.Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(15));
        var adding = GitWorkspace.AddAsync(repo.Original, repo.Head, path, cancel.Token);
        while (!adding.IsCompleted && !File.Exists(Path.Combine(path, "checkout-started")))
            await Task.Delay(TimeSpan.FromMilliseconds(10), repo.Token);
        Assert.False(adding.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adding);
        Assert.False(Directory.Exists(path));
        Assert.Single((await repo.GitAsync(repo.Original, "worktree", "list", "--porcelain"))
            .Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removal_preserves_the_worktree_and_reports_an_error_if_git_refuses()
    {
        await using var repo = await TestRepository.CreateAsync();
        var arena = await repo.AddWorktreeAsync("arena");
        await repo.GitAsync(repo.Original, "worktree", "lock", arena);
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                GitWorkspace.RemoveAsync(repo.Original, arena, repo.Token));

            Assert.Contains("Git worktree failed", error.Message, StringComparison.Ordinal);
            var cleanup = await Assert.ThrowsAsync<ArenaCleanupException>(() =>
                GitWorkspace.CleanupAsync(repo.Original, arena, TimeSpan.FromMinutes(1)));
            Assert.Contains(arena, cleanup.Message, StringComparison.Ordinal);
            Assert.True(Directory.Exists(arena));
        }
        finally
        {
            await repo.GitAsync(repo.Original, "worktree", "unlock", arena);
        }

        await GitWorkspace.RemoveAsync(repo.Original, arena, repo.Token);
        Assert.False(Directory.Exists(arena));
    }

    internal sealed class TestRepository(DirectoryInfo scratch, CancellationToken token) : IAsyncDisposable
    {
        private readonly List<string> _worktrees = [];

        public string Original { get; } = Path.Combine(scratch.FullName, "original");

        public CancellationToken Token { get; } = token;

        public string Head { get; private set; } = "";

        public static async Task<TestRepository> CreateAsync(string source = "base\n")
        {
            var scratch = Directory.CreateTempSubdirectory("ntilde-arena-git-tests-");
            var repo = new TestRepository(scratch, TestContext.Current.CancellationToken);
            try
            {
                Directory.CreateDirectory(repo.Original);
                await repo.GitAsync(repo.Original, "init", "--initial-branch=main");
                await repo.GitAsync(repo.Original, "config", "user.name", "Arena Tests");
                await repo.GitAsync(repo.Original, "config", "user.email", "arena-tests@example.invalid");
                await repo.GitAsync(repo.Original, "config", "core.autocrlf", "false");
                // Personal ignore rules must not hide untracked fixture files from patch capture.
                await repo.GitAsync(repo.Original, "config", "core.excludesFile", Path.Combine(scratch.FullName, "no-excludes"));
                // Personal attributes must not change the line endings that the tests compare.
                await repo.GitAsync(repo.Original, "config", "core.attributesFile", Path.Combine(scratch.FullName, "no-attributes"));
                await repo.GitAsync(repo.Original, "config", "commit.gpgsign", "false");
                Directory.CreateDirectory(Path.Combine(repo.Original, "candidate-tests"));
                await File.WriteAllTextAsync(Path.Combine(repo.Original, "source.txt"), source, repo.Token);
                await File.WriteAllTextAsync(Path.Combine(repo.Original, "obsolete.txt"), "old\n", repo.Token);
                await File.WriteAllTextAsync(Path.Combine(repo.Original, "candidate-tests", "existing.txt"), "base test\n", repo.Token);
                await repo.GitAsync(repo.Original, "add", ".");
                await repo.GitAsync(repo.Original, "commit", "-m", "base");
                repo.Head = await GitWorkspace.GetCleanHeadAsync(repo.Original, repo.Token);
                return repo;
            }
            catch
            {
                await repo.DisposeAsync();
                throw;
            }
        }

        public async Task<string> AddWorktreeAsync(string name)
        {
            var path = Path.Combine(scratch.FullName, name);
            await GitWorkspace.AddAsync(Original, Head, path, Token);
            _worktrees.Add(path);
            return path;
        }

        public async Task<string> GitAsync(string directory, params string[] arguments)
        {
            string[] command = ["-c", "core.hooksPath=/dev/null", .. arguments];
            var result = await ProcessRunner.RunAsync("git", command, directory, Token);
            Assert.True(result.ExitCode == 0, result.Error);
            return result.Output;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                foreach (var path in _worktrees)
                    await GitWorkspace.RemoveAsync(Original, path, CancellationToken.None);
            }
            finally
            {
                // Git for Windows marks loose objects read-only. Only clear attributes
                // inside the disposable repository, never follow a test-created link.
                if (OperatingSystem.IsWindows())
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    };
                    foreach (var file in scratch.EnumerateFiles("*", options))
                    {
                        if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                            file.Attributes &= ~FileAttributes.ReadOnly;
                    }
                }
                scratch.Delete(recursive: true);
            }
        }
    }
}
