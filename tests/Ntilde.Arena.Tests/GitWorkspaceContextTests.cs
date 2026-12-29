using Xunit;

namespace Ntilde.Arena.Tests;

public sealed class GitWorkspaceContextTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("1000")]
    public async Task Middle_line_edit_replays_and_adopts_with_three_lines_of_context(string context)
    {
        const string original = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\n";
        var edited = original.Replace("five", "changed", StringComparison.Ordinal);
        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync(original);
        var source = Path.Combine(repo.Original, "source.txt");
        await repo.GitAsync(repo.Original, "config", "--local", "diff.context", context);

        var participant = await repo.AddWorktreeAsync("participant");
        await File.WriteAllTextAsync(Path.Combine(participant, "source.txt"), edited, repo.Token);
        await File.WriteAllTextAsync(Path.Combine(participant, "candidate-tests", "new.txt"), "test\n", repo.Token);
        var patch = await GitWorkspace.CaptureAsync(participant, repo.Head, "candidate-tests", repo.Token);

        var evaluation = await repo.AddWorktreeAsync("evaluation");
        await GitWorkspace.ApplyAsync(evaluation, patch.Implementation, repo.Token);
        Assert.Equal(edited, await File.ReadAllTextAsync(Path.Combine(evaluation, "source.txt"), repo.Token));
        Assert.Contains("@@ -2,7 +2,7 @@", patch.Implementation, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(evaluation, "candidate-tests", "new.txt")));
        Assert.Contains("candidate-tests/new.txt", patch.Tests, StringComparison.Ordinal);
        Assert.DoesNotContain("source.txt", patch.Tests, StringComparison.Ordinal);

        await GitWorkspace.AdoptAsync(repo.Original, repo.Head, patch.Implementation, repo.Token);
        Assert.Equal(edited, await File.ReadAllTextAsync(source, repo.Token));
        Assert.Equal(original, await repo.GitAsync(repo.Original, "show", ":source.txt"));
        Assert.Equal(context, (await repo.GitAsync(repo.Original, "config", "--local", "diff.context")).TrimEnd());
    }
}
