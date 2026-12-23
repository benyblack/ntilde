namespace Ntilde.Arena.Tests;

public sealed class RefereeResolveToolTests : IDisposable
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    private const string UnixOnly = "Requires Unix executable permissions.";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ref-check-");
    private const string Tool = "permission-probe";

    private string Dir(string name) => _root.CreateSubdirectory(name).FullName;
    private static string FileName(string dir) => Path.Combine(dir, Tool);
    private static string Resolve(params string[] dirs) =>
        ProcessRunner.ResolveTool(Tool, string.Join(Path.PathSeparator, dirs));

    private string Make(string name, UnixFileMode mode = UnixFileMode.UserExecute)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var dir = Dir(name);
        File.WriteAllText(FileName(dir), "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(FileName(dir), UnixFileMode.UserRead | UnixFileMode.UserWrite | mode);
        return dir;
    }

    [Theory(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    [InlineData(UnixFileMode.None)]
    [InlineData(UnixFileMode.GroupExecute)]
    [InlineData(UnixFileMode.OtherExecute)]
    public void OwnerCannotExecuteFirstHit(UnixFileMode bits)
    {
        Assert.SkipWhen(bits != UnixFileMode.None && Environment.IsPrivilegedProcess,
            "Privileged users can execute a file with any execute bit set.");
        var blocked = Make("blocked", bits);
        var ok = Make("runnable with spaces");
        Assert.Equal(FileName(ok), Resolve(blocked, ok));
    }

    [Fact(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    public void NoExecutable() => Assert.Throws<InvalidOperationException>(() => Resolve(Make("blocked", UnixFileMode.None)));

    [Fact(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    public void FirstRunnableWins()
    {
        var first = Make("first");
        Assert.Equal(FileName(first), Resolve(first, Make("second")));
    }

    [Fact(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    public void RelativeEntriesIgnored()
    {
        var ok = Make("ok");
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, Make("relative"));
        Assert.Equal(FileName(ok), Resolve(relative, ok));
    }

    [Fact(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    public void AbsolutePathUnchanged()
    {
        var explicitFile = FileName(Make("explicit", UnixFileMode.None));
        Assert.Equal(explicitFile, ProcessRunner.ResolveTool(explicitFile, Make("alt")));
    }

    [Fact(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    public void ExecutableSymlink()
    {
        var link = Dir("link");
        File.CreateSymbolicLink(FileName(link), FileName(Make("target")));
        Assert.Equal(FileName(link), Resolve(link, Make("alt")));
    }

    [Fact(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    public void DanglingSymlink()
    {
        var link = Dir("link");
        File.CreateSymbolicLink(FileName(link), FileName(Dir("missing")));
        var ok = Make("ok");
        Assert.Equal(FileName(ok), Resolve(link, ok));
    }

    [Fact(SkipWhen = nameof(IsWindows), Skip = UnixOnly)]
    public void DirectorySkipped()
    {
        var dir = Dir("dir");
        Directory.CreateDirectory(FileName(dir));
        var ok = Make("ok");
        Assert.Equal(FileName(ok), Resolve(dir, ok));
    }

    public void Dispose() => _root.Delete(true);
}
