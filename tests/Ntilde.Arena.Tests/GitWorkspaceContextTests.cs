using Xunit;

namespace Ntilde.Arena.Tests;

public sealed class GitWorkspaceContextTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("1000")]
    public async Task Middle_line_edit_replays_and_adopts_with_three_lines_of_context(string context)
    {
        await using var repo = await GitWorkspaceTests.TestRepository.CreateAsync();
        const string original = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\n";
        var edited = original.Replace("five", "changed", StringComparison.Ordinal);
        var source = Path.Combine(repo.Original, "source.txt");
        await File.WriteAllTextAsync(source, original, repo.Token);
        await repo.GitAsync(repo.Original, "commit", "-am", "Add surrounding lines");
        await repo.GitAsync(repo.Original, "config", "--local", "diff.context", context);
        var head = await GitWorkspace.GetCleanHeadAsync(repo.Original, repo.Token);

        var participant = repo.Original + "-participant";
        var evaluation = repo.Original + "-evaluation";
        try
        {
            await GitWorkspace.AddAsync(repo.Original, head, participant, repo.Token);
            await File.WriteAllTextAsync(Path.Combine(participant, "source.txt"), edited, repo.Token);
            await File.WriteAllTextAsync(Path.Combine(participant, "candidate-tests", "new.txt"), "test\n", repo.Token);
            var patch = await GitWorkspace.CaptureAsync(participant, head, "candidate-tests", repo.Token);

            await GitWorkspace.AddAsync(repo.Original, head, evaluation, repo.Token);
            await GitWorkspace.ApplyAsync(evaluation, patch.Implementation, repo.Token);
            Assert.Equal(edited, await File.ReadAllTextAsync(Path.Combine(evaluation, "source.txt"), repo.Token));
            Assert.Contains("@@ -2,7 +2,7 @@", patch.Implementation, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(evaluation, "candidate-tests", "new.txt")));
            Assert.Contains("candidate-tests/new.txt", patch.Tests, StringComparison.Ordinal);
            Assert.DoesNotContain("source.txt", patch.Tests, StringComparison.Ordinal);

            await GitWorkspace.AdoptAsync(repo.Original, head, patch.Implementation, repo.Token);
            Assert.Equal(edited, await File.ReadAllTextAsync(source, repo.Token));
            Assert.Equal(original, await repo.GitAsync(repo.Original, "show", ":source.txt"));
            Assert.Equal(context, (await repo.GitAsync(repo.Original, "config", "--local", "diff.context")).TrimEnd());
        }
        finally
        {
            await GitWorkspace.RemoveAsync(repo.Original, evaluation, CancellationToken.None);
            await GitWorkspace.RemoveAsync(repo.Original, participant, CancellationToken.None);
        }
    }
}
