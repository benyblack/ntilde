using Xunit;

namespace Ntilde.Arena.Tests;

public sealed class GitWorkspaceConcurrencyTests
{
    [Fact]
    public async Task Only_one_worktree_registers_at_a_time_per_repository()
    {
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
