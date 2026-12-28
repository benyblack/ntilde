using Xunit;

namespace Ntilde.Arena.Tests;

// The variable belongs to the whole test process, so no other test may run while it is set.
[CollectionDefinition(nameof(GitWorkspaceEnvironmentTests), DisableParallelization = true)]
[Collection(nameof(GitWorkspaceEnvironmentTests))]
public sealed class GitWorkspaceEnvironmentTests
{
    [Theory]
    [InlineData("--unified=0")]
    [InlineData("-u1000")]
    public async Task Capture_ignores_inherited_diff_options(string options)
    {
        const string original = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\n";
        var edited = original.Replace("five", "changed", StringComparison.Ordinal);
        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync(original);
        var participant = await repo.AddWorktreeAsync("participant");
        await File.WriteAllTextAsync(Path.Combine(participant, "source.txt"), edited, repo.Token);

        GitPatch patch;
        var previous = Environment.GetEnvironmentVariable("GIT_DIFF_OPTS");
        Environment.SetEnvironmentVariable("GIT_DIFF_OPTS", options);
        try
        {
            patch = await GitWorkspace.CaptureAsync(participant, repo.Head, "candidate-tests", repo.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_DIFF_OPTS", previous);
        }

        Assert.Contains("@@ -2,7 +2,7 @@", patch.Implementation, StringComparison.Ordinal);
        var evaluation = await repo.AddWorktreeAsync("evaluation");
        await GitWorkspace.ApplyAsync(evaluation, patch.Implementation, repo.Token);
        Assert.Equal(edited, await File.ReadAllTextAsync(Path.Combine(evaluation, "source.txt"), repo.Token));
    }
}
