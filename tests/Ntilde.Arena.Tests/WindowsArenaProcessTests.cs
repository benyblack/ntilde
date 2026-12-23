using System.Diagnostics;
using System.Globalization;
using Xunit;

namespace Ntilde.Arena.Tests;

public sealed class WindowsArenaProcessTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    private static string PowerShell => Path.Combine(Environment.SystemDirectory,
        "WindowsPowerShell", "v1.0", "powershell.exe");

    [Fact(SkipUnless = nameof(IsWindows), Skip = "Requires Windows PowerShell.")]
    public async Task PassesStandardInputAndSignalsEndOfFile()
    {
        const string input = "arena input";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await ProcessRunner.RunAsync(PowerShell,
            ["-NoProfile", "-NonInteractive", "-Command", "[Console]::Out.Write([Console]::In.ReadToEnd())"],
            Path.GetTempPath(), timeout.Token, input);
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal(input, result.Output);
    }

    [Fact(SkipUnless = nameof(IsWindows), Skip = "Requires Windows Job Objects.")]
    public async Task TerminatesHelperThatKeepsPipesOpenAfterRootExits()
    {
        if (!OperatingSystem.IsWindows()) return;
        var marker = Path.GetTempFileName();
        try
        {
            var startInfo = new ProcessStartInfo { FileName = PowerShell, WorkingDirectory = Path.GetTempPath() };
            // Use an independent startup signal. Neither pipe should have any output
            // or reach EOF while the helper is alive and its launcher has exited.
            startInfo.Environment["ARENA_HELPER_PID"] = marker;
            const string script = """
                $ErrorActionPreference = 'Stop'
                $start = New-Object System.Diagnostics.ProcessStartInfo
                $start.FileName = Join-Path $PSHOME 'powershell.exe'
                $start.Arguments = '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60'
                $start.UseShellExecute = $false
                $start.CreateNoWindow = $true
                $start.RedirectStandardInput = $true
                $child = [System.Diagnostics.Process]::Start($start)
                $child.StandardInput.Close()
                [IO.File]::WriteAllText($env:ARENA_HELPER_PID, $child.Id.ToString())
                exit 23
                """;
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var process = WindowsArenaProcess.Start(startInfo);
            process.StandardInput.Dispose();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(23, process.ExitCode);
            var id = await File.ReadAllTextAsync(marker, timeout.Token);
            using var helper = Process.GetProcessById(int.Parse(id, CultureInfo.InvariantCulture));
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
        finally
        {
            File.Delete(marker);
        }
    }
}
