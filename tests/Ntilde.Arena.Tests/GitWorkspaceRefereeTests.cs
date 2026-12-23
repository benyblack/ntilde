using TestRepository = Ntilde.Arena.Tests.GitWorkspaceTests.TestRepository;

namespace Ntilde.Arena.Tests;

public sealed class GitWorkspaceRefereeTests
{
    private const string TestDirectory = "candidate-tests";
    private const string SourceFile = "source.txt";
    private static readonly string[] BaseLines = Enumerable.Range(1, 44).Select(SourceLine).ToArray();

    [Theory]
    [InlineData("0", "0")]
    [InlineData("24", "0")]
    [InlineData("3", "24")]
    public async Task Capture_uses_three_context_lines_for_each_interior_edit(
        string configuredContext, string interHunkContext)
    {
        await using var repo = await TestRepository.CreateAsync(AsFile(BaseLines));
        await repo.GitAsync(repo.Original, "config", "--local", "diff.context", configuredContext);
        await repo.GitAsync(repo.Original, "config", "--local", "diff.interHunkContext", interHunkContext);
        var participant = await repo.AddWorktreeAsync("participant");
        var edited = (string[])BaseLines.Clone();
        edited[7] = "first edit";
        edited[33] = "second edit";
        await File.WriteAllTextAsync(Path.Combine(participant, SourceFile), AsFile(edited), repo.Token);

        var patch = await GitWorkspace.CaptureAsync(participant, repo.Head, TestDirectory, repo.Token);
        var lines = patch.Implementation.Split('\n');
        var firstHunk = Array.FindIndex(lines, line => line.StartsWith("@@ ", StringComparison.Ordinal));
        Assert.True(firstHunk >= 0, patch.Implementation);
        Assert.Equal(
            [
                "@@ -5,7 +5,7 @@", $" {SourceLine(5)}", $" {SourceLine(6)}", $" {SourceLine(7)}",
                $"-{SourceLine(8)}", "+first edit", $" {SourceLine(9)}", $" {SourceLine(10)}", $" {SourceLine(11)}",
                "@@ -31,7 +31,7 @@", $" {SourceLine(31)}", $" {SourceLine(32)}", $" {SourceLine(33)}",
                $"-{SourceLine(34)}", "+second edit", $" {SourceLine(35)}", $" {SourceLine(36)}", $" {SourceLine(37)}",
                "",
            ],
            lines[firstHunk..]);
        Assert.Empty(patch.Tests);
        Assert.Equal(configuredContext, (await repo.GitAsync(repo.Original, "config", "--local", "--get", "diff.context")).Trim());
        Assert.Equal(interHunkContext, (await repo.GitAsync(repo.Original, "config", "--local", "--get", "diff.interHunkContext")).Trim());
    }

    [Fact]
    public async Task Replay_and_adopt_captured_patches_preserve_the_split_and_leave_changes_unstaged()
    {
        await using var repo = await TestRepository.CreateAsync(AsFile(BaseLines));
        await repo.GitAsync(repo.Original, "config", "--local", "diff.context", "0");
        var participant = await repo.AddWorktreeAsync("participant");
        var staged = (string[])BaseLines.Clone();
        staged[7] = "stage only";
        await File.WriteAllTextAsync(Path.Combine(participant, SourceFile), AsFile(staged), repo.Token);
        await repo.GitAsync(participant, "add", "--", SourceFile);

        var final = (string[])BaseLines.Clone();
        final[7] = "final source";
        var expectedSource = AsFile(final);
        await File.WriteAllTextAsync(Path.Combine(participant, SourceFile), expectedSource, repo.Token);
        var newTest = Path.Combine(TestDirectory, "new.txt");
        const string expectedTest = "new candidate test\n";
        await File.WriteAllTextAsync(Path.Combine(participant, newTest), expectedTest, repo.Token);
        var configPath = Path.Combine(repo.Original, ".git", "config");
        var beforeConfig = await File.ReadAllBytesAsync(configPath, repo.Token);

        var patch = await GitWorkspace.CaptureAsync(participant, repo.Head, TestDirectory, repo.Token);
        Assert.Equal(AsFile(staged), await repo.GitAsync(participant, "show", $":{SourceFile}"));

        var replay = await repo.AddWorktreeAsync("replay");
        await GitWorkspace.ApplyAsync(replay, patch.Implementation, repo.Token);
        Assert.Equal(expectedSource, await File.ReadAllTextAsync(Path.Combine(replay, SourceFile), repo.Token));
        Assert.False(File.Exists(Path.Combine(replay, newTest)));
        await GitWorkspace.ApplyAsync(replay, patch.Tests, repo.Token);
        Assert.Equal(expectedSource, await File.ReadAllTextAsync(Path.Combine(replay, SourceFile), repo.Token));
        Assert.Equal(expectedTest, await File.ReadAllTextAsync(Path.Combine(replay, newTest), repo.Token));
        Assert.Empty(await repo.GitAsync(replay, "diff", "--cached", "--name-only"));

        await GitWorkspace.AdoptAsync(repo.Original, repo.Head, patch.Implementation, repo.Token);
        Assert.Equal(expectedSource, await File.ReadAllTextAsync(Path.Combine(repo.Original, SourceFile), repo.Token));
        Assert.False(File.Exists(Path.Combine(repo.Original, newTest)));
        Assert.Empty(await repo.GitAsync(repo.Original, "diff", "--cached", "--name-only"));
        Assert.Equal(beforeConfig, await File.ReadAllBytesAsync(configPath, repo.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Applying_an_interior_zero_context_patch_still_requires_context(bool adopt)
    {
        await using var repo = await TestRepository.CreateAsync(AsFile(BaseLines));
        await repo.GitAsync(repo.Original, "config", "--local", "diff.context", "0");
        var contextFree = AsFile(
        [
            $"diff --git a/{SourceFile} b/{SourceFile}",
            $"--- a/{SourceFile}",
            $"+++ b/{SourceFile}",
            "@@ -8 +8 @@",
            $"-{SourceLine(8)}",
            "+replacement",
        ]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => adopt
            ? GitWorkspace.AdoptAsync(repo.Original, repo.Head, contextFree, repo.Token)
            : GitWorkspace.ApplyAsync(repo.Original, contextFree, repo.Token));

        Assert.Equal(AsFile(BaseLines), await File.ReadAllTextAsync(Path.Combine(repo.Original, SourceFile), repo.Token));
        Assert.Equal(repo.Head, await GitWorkspace.GetCleanHeadAsync(repo.Original, repo.Token));
    }

    private static string SourceLine(int line) => FormattableString.Invariant($"{line} source line");

    private static string AsFile(IEnumerable<string> lines) => string.Join('\n', lines) + "\n";
}
