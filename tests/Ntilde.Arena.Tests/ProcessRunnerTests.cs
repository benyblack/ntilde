using System.Diagnostics;
using System.Globalization;
using Xunit;

namespace Ntilde.Arena.Tests
{
    public sealed class ProcessRunnerTests
    {
        [Fact]
        public async Task PassesLiteralArgumentsAndUtf8Input()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var directory = Directory.CreateTempSubdirectory();
            try
            {
                const string argument = "literal argument $(exit 4); 'quoted'";
                const string input = "مرحبا\r\nfrom stdin\n";
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var result = await ProcessRunner.RunAsync(
                    "/bin/sh",
                    ["-c", "printf '<%s>\r\n' \"$1\"; cat; printf 'stderr' >&2", "argv0", argument],
                    directory.FullName, timeout.Token, input);

                Assert.Equal(0, result.ExitCode);
                Assert.Equal($"<{argument}>\r\n{input}", result.Output);
                Assert.Equal("stderr", result.Error);
                Assert.False(result.Truncated);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [Fact]
        public async Task DrainsBothStreamsAndRetainsOnlyTheirTails()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            const string script = "head -c 262144 /dev/zero & head -c 262144 /dev/zero >&2 & wait; printf stdout; printf stderr >&2";
            var result = await ProcessRunner.RunAsync(
                "/bin/sh", ["-c", script], Path.GetTempPath(), timeout.Token, outputLimit: 16);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(new string('\0', 10) + "stdout", result.Output);
            Assert.Equal(new string('\0', 10) + "stderr", result.Error);
            Assert.True(result.Truncated);
        }

        [Fact]
        public async Task UsesRequestedWorkingDirectoryAndCustomEnvironment()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var environment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["GIT_INDEX_FILE"] = "explicit-index",
                    ["PWD"] = "/wrong/directory",
                };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var result = await ProcessRunner.RunAsync(
                    "/usr/bin/env", [], directory.FullName, timeout.Token, environment: environment);

                Assert.Equal(0, result.ExitCode);
                var lines = result.Output.Split('\n');
                Assert.Contains($"PWD={directory.FullName}", lines);
                Assert.Contains("GIT_INDEX_FILE=explicit-index", lines);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ReapsBackgroundHelperEvenWhenLauncherExitsFirst(bool cancel)
        {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses Unix process groups.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var directory = Directory.CreateTempSubdirectory();
            Process? child = null;
            try
            {
                // Capture a live handle before releasing the parent. The helper keeps
                // both output pipes open, so waiting for EOF before cleanup deadlocks.
                const string script = "sleep 60 & echo $! > pid; mv pid ready; " +
                    "while [ ! -f release ]; do sleep 0.02; done; printf done; exit 23";
                var run = ProcessRunner.RunAsync("/bin/sh", ["-c", script], directory.FullName, stop.Token);
                var ready = Path.Combine(directory.FullName, "ready");
                while (!File.Exists(ready))
                {
                    if (run.IsCompleted) await run;
                    await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
                }

                var pid = int.Parse(await File.ReadAllTextAsync(ready, timeout.Token), CultureInfo.InvariantCulture);
                child = Process.GetProcessById(pid);
                Assert.False(child.HasExited);
                if (cancel)
                {
                    stop.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                }
                else
                {
                    await File.WriteAllTextAsync(Path.Combine(directory.FullName, "release"), "", timeout.Token);
                    var result = await run;
                    Assert.Equal(23, result.ExitCode);
                    Assert.Equal("done", result.Output);
                }
                await child.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                stop.Cancel();
                if (child is { HasExited: false }) child.Kill();
                child?.Dispose();
                directory.Delete(recursive: true);
            }
        }

        [Fact]
        public async Task CancelsRunningProcessBeforeReturning()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var ready = Path.Combine(directory.FullName, "ready");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var run = ProcessRunner.RunAsync(
                    "/bin/sh", ["-c", "printf '%s\n' \"$$\" > ready; sleep 60 & wait"],
                    directory.FullName, timeout.Token);

                int pid;
                while (!File.Exists(ready) || !int.TryParse(
                    await File.ReadAllTextAsync(ready, timeout.Token), CultureInfo.InvariantCulture, out pid))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
                }

                timeout.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                try
                {
                    using var process = Process.GetProcessById(pid);
                    Assert.True(process.HasExited);
                }
                catch (ArgumentException)
                {
                    // The OS has already reaped the process.
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }
}
