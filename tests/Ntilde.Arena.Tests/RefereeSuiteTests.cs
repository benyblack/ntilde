using Xunit;

namespace Ntilde.Arena.Tests;

public sealed class RefereeSuiteTests
{
    [Fact]
    public async Task Install_copies_only_the_snapshotted_bytes_and_keeps_existing_tests()
    {
        using var fixture = new Fixture();
        var nestedSource = Directory.CreateDirectory(Path.Combine(fixture.Source, "fixtures"));
        var nestedFile = Path.Combine(nestedSource.FullName, "test-data.bin");
        byte[] contents = [0, 0xff, 13, 10];
        await File.WriteAllBytesAsync(nestedFile, contents, fixture.Token);
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "new-test.txt"), "referee test", fixture.Token);
        await File.WriteAllTextAsync(Path.Combine(fixture.WorktreeTests, "existing.txt"), "existing test", fixture.Token);

        var suite = await fixture.LoadAsync();
        File.Delete(nestedFile);
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "new-test.txt"), "modified", fixture.Token);
        await suite.InstallAsync(fixture.Worktree, Fixture.TestDirectory, fixture.Token);

        Assert.Equal(contents, await File.ReadAllBytesAsync(
            Path.Combine(fixture.WorktreeTests, "fixtures", "test-data.bin"), fixture.Token));
        Assert.Equal("referee test", await File.ReadAllTextAsync(
            Path.Combine(fixture.WorktreeTests, "new-test.txt"), fixture.Token));
        Assert.Equal("existing test", await File.ReadAllTextAsync(
            Path.Combine(fixture.WorktreeTests, "existing.txt"), fixture.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.RepositoryTests));
    }

    [Fact]
    public async Task Install_preserves_snapshotted_execute_bits_and_uses_default_read_write_permissions()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var fixture = new Fixture();
        var source = Path.Combine(fixture.Source, "check.sh");
        var defaultModeFile = Path.Combine(fixture.WorktreeTests, "default-mode.txt");
        await File.WriteAllTextAsync(source, "#!/bin/sh\nexit 0\n", fixture.Token);
        await File.WriteAllTextAsync(defaultModeFile, "", fixture.Token);
        File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);

        var suite = await fixture.LoadAsync();
        File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await suite.InstallAsync(fixture.Worktree, Fixture.TestDirectory, fixture.Token);

        var installedMode = File.GetUnixFileMode(Path.Combine(fixture.WorktreeTests, "check.sh"));
        Assert.Equal(File.GetUnixFileMode(defaultModeFile) | UnixFileMode.UserExecute, installedMode);
    }

    [Fact]
    public async Task Load_rejects_an_empty_suite_and_existing_destination()
    {
        using var fixture = new Fixture();
        var empty = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync());
        Assert.Contains("at least one", empty.Message, StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "existing.txt"), "", fixture.Token);
        await File.WriteAllTextAsync(Path.Combine(fixture.RepositoryTests, "existing.txt"), "existing", fixture.Token);
        var collision = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync());
        Assert.Contains("conflicts", collision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_rejects_repo_overlap_and_an_aliased_ancestor()
    {
        using var fixture = new Fixture();
        var nestedSource = Directory.CreateDirectory(Path.Combine(fixture.Repository, "referee")).FullName;

        await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync(fixture.Root));
        await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync(fixture.Repository));
        await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync(nestedSource));

        if (OperatingSystem.IsWindows())
            return;

        var alias = Path.Combine(fixture.Root, "alias");
        Directory.CreateSymbolicLink(alias, fixture.Repository);
        var error = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync(Path.Combine(alias, "referee")));
        Assert.Contains("non-nested", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../tests")]
    [InlineData("tests/../test")]
    [InlineData("tests\\..\\test")]
    [InlineData(".GiT/refs")]
    public async Task Load_rejects_unsafe_test_paths(string testDirectory)
    {
        using var fixture = new Fixture();
        var error = await Assert.ThrowsAsync<ArenaSetupException>(() =>
            RefereeSuite.LoadAsync(fixture.Source, fixture.Repository, testDirectory, fixture.Token));
        Assert.Contains("safe file and folder names", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_rejects_git_metadata_and_source_symlinks()
    {
        using var fixture = new Fixture();
        var metadata = Directory.CreateDirectory(Path.Combine(fixture.Source, ".git"));
        var gitError = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync());
        Assert.Contains("Git metadata", gitError.Message, StringComparison.Ordinal);
        metadata.Delete();

        if (OperatingSystem.IsWindows())
            return;

        File.CreateSymbolicLink(Path.Combine(fixture.Source, "test.txt"), Path.Combine(fixture.RepositoryTests, "missing.txt"));
        var linkError = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync());
        Assert.Contains("symbolic links", linkError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_rejects_a_collision_before_writing_other_files()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "added.txt"), "new", fixture.Token);
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "collision.txt"), "referee", fixture.Token);
        var suite = await fixture.LoadAsync();
        var collision = Path.Combine(fixture.WorktreeTests, "collision.txt");
        await File.WriteAllTextAsync(collision, "existing", fixture.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            suite.InstallAsync(fixture.Worktree, Fixture.TestDirectory, fixture.Token));

        Assert.Equal("existing", await File.ReadAllTextAsync(collision, fixture.Token));
        Assert.False(File.Exists(Path.Combine(fixture.WorktreeTests, "added.txt")));
    }

    [Fact]
    public async Task Install_rejects_symlinked_destination_ancestors()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var fixture = new Fixture();
        var nested = Directory.CreateDirectory(Path.Combine(fixture.Source, "nested"));
        await File.WriteAllTextAsync(Path.Combine(nested.FullName, "new-test.txt"), "referee", fixture.Token);
        var suite = await fixture.LoadAsync();
        Directory.CreateSymbolicLink(Path.Combine(fixture.WorktreeTests, "nested"), fixture.RepositoryTests);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            suite.InstallAsync(fixture.Worktree, Fixture.TestDirectory, fixture.Token));

        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.RepositoryTests));
    }

    [Fact]
    public async Task Load_rejects_excessive_total_bytes()
    {
        using var fixture = new Fixture();
        using (var file = File.Create(Path.Combine(fixture.Source, "large.bin")))
            file.SetLength(16 * 1024 * 1024 + 1);

        var error = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync());
        Assert.Contains("16 MiB", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_rejects_excessive_file_count()
    {
        using var fixture = new Fixture();
        for (var index = 0; index < 257; index++)
            await File.WriteAllBytesAsync(Path.Combine(fixture.Source, $"test-{index}.bin"), new byte[] { 1 }, fixture.Token);

        var error = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync());
        Assert.Contains("256-file", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_rejects_a_fifo_without_opening_it()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var fixture = new Fixture();
        var result = await ProcessRunner.RunAsync("/bin/sh", ["-c", "mkfifo fifo"], fixture.Source, fixture.Token);
        Assert.Equal(0, result.ExitCode);

        var error = await Assert.ThrowsAsync<ArenaSetupException>(() => fixture.LoadAsync());
        Assert.Contains("regular files", error.Message, StringComparison.Ordinal);
    }

    private sealed class Fixture : IDisposable
    {
        internal const string TestDirectory = "tests";
        private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("ntilde-arena-referee-");

        internal Fixture()
        {
            Directory.CreateDirectory(Source);
            Directory.CreateDirectory(RepositoryTests);
            Directory.CreateDirectory(WorktreeTests);
        }

        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal string Root => _scratch.FullName;
        internal string Source => Path.Combine(Root, "referee");
        internal string Repository => Path.Combine(Root, "original");
        internal string RepositoryTests => Path.Combine(Repository, TestDirectory);
        internal string Worktree => Path.Combine(Root, "evaluation");
        internal string WorktreeTests => Path.Combine(Worktree, TestDirectory);

        internal Task<RefereeSuite> LoadAsync(string? source = null) =>
            RefereeSuite.LoadAsync(source ?? Source, Repository, TestDirectory, Token);

        public void Dispose() => _scratch.Delete(recursive: true);
    }
}
