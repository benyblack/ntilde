using System.Diagnostics;
using System.Globalization;
using System.Text;
using Xunit;

namespace Ntilde.Arena.Tests
{
    public sealed class WindowsArenaProcessTests
    {
        public static bool IsWindows => OperatingSystem.IsWindows();

        [Fact(SkipUnless = nameof(IsWindows), Skip = "Requires Windows Job Objects.")]
        public async Task TerminatesHelperThatKeepsPipesOpenAfterRootExits()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                WorkingDirectory = Path.GetTempPath(),
            };
            const string childScript = "[Console]::WriteLine($PID); Start-Sleep -Seconds 60";
            const string input = "arena input";
            var rootScript = $$"""
                $ErrorActionPreference = 'Stop'
                if ([Console]::In.ReadToEnd() -cne '{{input}}') { throw 'Incorrect standard input' }
                $start = New-Object System.Diagnostics.ProcessStartInfo
                $start.FileName = Join-Path $PSHOME 'powershell.exe'
                $start.Arguments = '-NoProfile -NonInteractive -EncodedCommand {{Encode(childScript)}}'
                $start.UseShellExecute = $false
                $start.CreateNoWindow = $true
                $start.RedirectStandardInput = $true
                $child = [System.Diagnostics.Process]::Start($start)
                $child.StandardInput.Close()
                exit 23
                """;
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Encode(rootScript) })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var process = WindowsArenaProcess.Start(startInfo);
            using (var stdin = process.StandardInput)
            {
                await stdin.WriteAsync(Encoding.UTF8.GetBytes(input), timeout.Token);
            }
            var started = await process.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.True(int.TryParse(started, CultureInfo.InvariantCulture, out var helperPid));
            using var helper = Process.GetProcessById(helperPid);

            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(23, process.ExitCode);
            Assert.False(helper.HasExited);

            using var cancelRead = new CancellationTokenSource();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(cancelRead.Token);
            Assert.False(output.IsCompleted);
            Assert.False(error.IsCompleted);
            cancelRead.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => error.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token));

            process.Terminate();
            await helper.WaitForExitAsync(timeout.Token);
            Assert.Empty(await output);
        }

        private static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }
}
