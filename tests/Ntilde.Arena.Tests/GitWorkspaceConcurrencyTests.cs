using Xunit;

namespace Ntilde.Arena.Tests;

public sealed class GitWorkspaceConcurrencyTests
{
    [Fact]
    public async Task Only_one_worktree_registers_at_a_time_per_repository()
    {
        // This samples real Git processes, so it can miss an overlap but never reports a false one.
        // The tests that hold the gate themselves do not depend on that timing.
        // Git on Windows can fail to delete a file while another process looks at it.
        if (OperatingSystem.IsWindows()) return;

        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync();
        var linked = await repo.AddWorktreeAsync("linked");
        var names = Enumerable.Range(0, 12).Select(index => $"overlap-{index}").ToArray();
        var metadata = names.Select(name => Path.Combine(repo.Original, ".git", "worktrees", name)).ToArray();
        // Git keeps this file in a worktree's metadata until the registration is complete.
        var markers = metadata.Select(directory => Path.Combine(directory, "locked")).ToArray();

        var adding = Task.WhenAll(names.Select((name, index) => GitWorkspace.AddAsync(
            index % 2 == 0 ? repo.Original : linked, repo.Head,
            Path.Combine(Path.GetDirectoryName(repo.Original)!, name), repo.Token)));
        var most = 0;
        while (!adding.IsCompleted)
        {
            // Two markers seen one after the other were not necessarily there together, so
            // look at the first one again.
            var present = markers.Where(File.Exists).ToArray();
            most = Math.Max(most, present.Count(File.Exists));
            await Task.Yield();
        }
        await adding;

        Assert.All(metadata, directory => Assert.True(Directory.Exists(directory)));
        Assert.True(most <= 1, $"{most} worktrees were registering at the same time.");
    }

    [Fact]
    public async Task Every_path_to_a_repository_shares_one_gate()
    {
        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync();
        await using var other = await GitWorkspaceTests.TestRepository.CreateAsync();
        var linked = await repo.AddWorktreeAsync("linked");
        var gate = await GitWorkspace.RegistrationGateAsync(repo.Original, repo.Token);

        Assert.Same(gate, await GitWorkspace.RegistrationGateAsync(linked, repo.Token));
        Assert.NotSame(gate, await GitWorkspace.RegistrationGateAsync(other.Original, repo.Token));

        var respelled = Path.Combine(Path.GetDirectoryName(repo.Original)!, "ORIGINAL");
        if (!Directory.Exists(respelled)) return;
        Assert.Same(gate, await GitWorkspace.RegistrationGateAsync(respelled, repo.Token));

        // Windows can refuse to move a directory right after Git used it.
        if (OperatingSystem.IsWindows()) return;
        // The linked worktree still points to the old spelling after a case-only rename.
        Directory.Move(repo.Original, respelled + "-moving");
        Directory.Move(respelled + "-moving", respelled);
        Assert.Same(gate, await GitWorkspace.RegistrationGateAsync(respelled, repo.Token));
        Assert.Same(gate, await GitWorkspace.RegistrationGateAsync(linked, repo.Token));
    }

    [Fact]
    public async Task An_add_does_not_start_while_the_gate_is_held_and_can_be_canceled()
    {
        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync();
        var gate = await GitWorkspace.RegistrationGateAsync(repo.Original, repo.Token);
        await gate.WaitAsync(repo.Token);
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(repo.Token);
            cancel.CancelAfter(TimeSpan.FromMilliseconds(500));
            var adding = GitWorkspace.AddAsync(repo.Original, repo.Head, repo.Original + "-queued", cancel.Token);

            // The gate is still held here, so waiting for it in the cleanup would hit this limit.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                adding.WaitAsync(TimeSpan.FromSeconds(30), repo.Token));
            Assert.False(Directory.Exists(repo.Original + "-queued"));
            Assert.False(Directory.Exists(Path.Combine(repo.Original, ".git", "worktrees", "original-queued")));
        }
        finally
        {
            gate.Release();
        }

        // The canceled add gave up its reservation of the path.
        await GitWorkspace.AddAsync(repo.Original, repo.Head, repo.Original + "-queued", repo.Token);
        await GitWorkspace.RemoveAsync(repo.Original, repo.Original + "-queued", repo.Token);
    }

    [Fact]
    public async Task Cleanup_reports_the_worktree_if_another_operation_never_finishes()
    {
        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync();
        var arena = await repo.AddWorktreeAsync("arena");
        var gate = await GitWorkspace.RegistrationGateAsync(repo.Original, repo.Token);
        await gate.WaitAsync(repo.Token);
        try
        {
            var error = await Assert.ThrowsAsync<ArenaCleanupException>(() => GitWorkspace.CleanupAsync(
                repo.Original, arena, TimeSpan.FromMinutes(1), gateTimeout: TimeSpan.FromMilliseconds(50)));
            Assert.Contains(arena, error.Message, StringComparison.Ordinal);
            Assert.True(Directory.Exists(arena));
        }
        finally
        {
            gate.Release();
        }

        await GitWorkspace.CleanupAsync(repo.Original, arena, TimeSpan.FromMinutes(1));
        Assert.False(Directory.Exists(arena));
    }

    [Fact]
    public async Task Overlapping_adds_and_removals_leave_only_complete_worktrees()
    {
        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync();
        // A linked worktree is a valid repository root and shares its metadata with the original.
        var linked = await repo.AddWorktreeAsync("linked");

        await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            var repository = index % 2 == 0 ? repo.Original : linked;
            for (var round = 0; round < 4; round++)
            {
                var path = $"{repo.Original}-{index}-{round}";
                await GitWorkspace.AddAsync(repository, repo.Head, path, repo.Token);
                Assert.Equal("base", (await File.ReadAllTextAsync(Path.Combine(path, "source.txt"), repo.Token)).TrimEnd());
                await GitWorkspace.CleanupAsync(repository, path, TimeSpan.FromMinutes(1));
                Assert.False(Directory.Exists(path));
            }
        }));

        Assert.Equal(2, (await repo.GitAsync(repo.Original, "worktree", "list", "--porcelain"))
            .Split('\n').Count(line => line.StartsWith("worktree ", StringComparison.Ordinal)));
    }
}
