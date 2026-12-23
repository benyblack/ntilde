using System.Runtime.Versioning;
using Xunit;

namespace Ntilde.Arena.Tests
{
    public sealed class ResolveToolTests : IDisposable
    {
        private const UnixFileMode NotExecutable = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        private const UnixFileMode Executable = NotExecutable | UnixFileMode.UserExecute;

        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

        public void Dispose() => _root.Delete(recursive: true);

        [Fact]
        public void SkipsNonExecutableFileEarlierOnPath()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var blocked = CreateTool("first", NotExecutable);
            var expected = CreateTool("second", Executable);

            Assert.Equal(expected, ProcessRunner.ResolveTool("tool", SearchPath(blocked, expected)));
        }

        [Fact]
        public void KeepsFirstOfSeveralExecutables()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var blocked = CreateTool("first", NotExecutable);
            var expected = CreateTool("second", Executable);
            var later = CreateTool("third", Executable);

            Assert.Equal(expected, ProcessRunner.ResolveTool("tool", SearchPath(blocked, expected, later)));
        }

        [Fact]
        public void SkipsFileExecutableOnlyByOtherUsers()
        {
            // A privileged user may execute a file when any execute bit is set.
            if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            {
                return;
            }

            var blocked = CreateTool("first", NotExecutable | UnixFileMode.OtherExecute);
            var expected = CreateTool("second", Executable);

            Assert.Equal(expected, ProcessRunner.ResolveTool("tool", SearchPath(blocked, expected)));
        }

        [Fact]
        public void ChecksSymbolicLinkTarget()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var blockedLink = CreateLink("first", CreateTool("blocked", NotExecutable));
            var expected = CreateLink("second", CreateTool("töol target", Executable));

            Assert.Equal(expected, ProcessRunner.ResolveTool("tool", SearchPath(blockedLink, expected)));
        }

        [Fact]
        public void SkipsDirectoryWithToolName()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var directory = Path.Combine(_root.FullName, "first", "tool");
            Directory.CreateDirectory(directory);
            var expected = CreateTool("second", Executable);

            Assert.Equal(expected, ProcessRunner.ResolveTool("tool", SearchPath(directory, expected)));
        }

        [Fact]
        public void ReportsNonExecutableFileWhenNothingIsRunnable()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var blocked = CreateTool("first", NotExecutable);
            var path = SearchPath(blocked);

            var exception = Assert.Throws<InvalidOperationException>(() => ProcessRunner.ResolveTool("tool", path));
            Assert.Contains(blocked, exception.Message, StringComparison.Ordinal);
            Assert.Contains("not executable", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void ReportsMissingTool()
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => ProcessRunner.ResolveTool("tool", _root.FullName));
            Assert.Contains("Could not find tool", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void ReturnsAbsolutePathUnchanged()
        {
            var file = Path.Combine(_root.FullName, "tool");
            Assert.Equal(file, ProcessRunner.ResolveTool(file, string.Empty));

            File.WriteAllText(file, string.Empty);
            Assert.Equal(file, ProcessRunner.ResolveTool(file, string.Empty));
        }

        [Fact]
        public void WindowsAddsExeAndKeepsFirstMatch()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var first = Path.Combine(_root.CreateSubdirectory("first").FullName, "tool.exe");
            var second = Path.Combine(_root.CreateSubdirectory("second").FullName, "tool.exe");
            File.WriteAllText(first, string.Empty);
            File.WriteAllText(second, string.Empty);

            Assert.Equal(first, ProcessRunner.ResolveTool("tool", SearchPath(first, second)));
        }

        private static string SearchPath(params string[] files) =>
            string.Join(Path.PathSeparator, files.Select(Path.GetDirectoryName));

        [UnsupportedOSPlatform("windows")]
        private string CreateTool(string directory, UnixFileMode mode)
        {
            var file = Path.Combine(_root.CreateSubdirectory(directory).FullName, "tool");
            File.WriteAllText(file, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(file, mode);
            return file;
        }

        private string CreateLink(string directory, string target)
        {
            var link = Path.Combine(_root.CreateSubdirectory(directory).FullName, "tool");
            File.CreateSymbolicLink(link, target);
            return link;
        }
    }
}
