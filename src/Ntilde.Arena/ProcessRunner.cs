using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Ntilde.Arena
{
    internal sealed record ProcessResult(int ExitCode, string Output, string Error, bool Truncated);

    internal static class ProcessRunner
    {
        private static readonly string[] GitRepositoryVariables =
        [
            "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_COMMON_DIR", "GIT_CONFIG", "GIT_CONFIG_COUNT",
            "GIT_CONFIG_PARAMETERS", "GIT_DIR", "GIT_GRAFT_FILE", "GIT_IMPLICIT_WORK_TREE",
            "GIT_INDEX_FILE", "GIT_NO_REPLACE_OBJECTS", "GIT_OBJECT_DIRECTORY", "GIT_PREFIX",
            "GIT_REPLACE_REF_BASE", "GIT_SHALLOW_FILE", "GIT_WORK_TREE",
        ];

        // Finder and other desktop launchers often omit package managers and user bin directories.
        // Use the same search path for the CLI itself and for tools it starts. Never search ".".
        internal static string ToolPath
        {
            get
            {
                var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                    .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Where(Path.IsPathFullyQualified).ToList();
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!OperatingSystem.IsWindows() && Path.IsPathFullyQualified(home))
                {
                    directories.Add(Path.Combine(home, ".local", "bin"));
                    directories.Add(Path.Combine(home, ".opencode", "bin"));
                    directories.Add(Path.Combine(home, ".dotnet"));
                }
                if (OperatingSystem.IsMacOS())
                {
                    directories.Add("/opt/homebrew/bin");
                    directories.Add("/usr/local/bin");
                    directories.Add("/usr/local/share/dotnet");
                }
                return string.Join(Path.PathSeparator, directories.Distinct(StringComparer.Ordinal));
            }
        }

        internal static string ResolveTool(string name, string path)
        {
            if (Path.IsPathFullyQualified(name)) return name;
            var file = OperatingSystem.IsWindows() && !Path.HasExtension(name) ? name + ".exe" : name;
            string? unusable = null;
            foreach (var directory in path.Split(Path.PathSeparator))
            {
                if (!Path.IsPathFullyQualified(directory)) continue;
                var candidate = Path.Combine(directory, file);
                if (!File.Exists(candidate)) continue;
                if (OperatingSystem.IsWindows() || CanExecute(candidate)) return candidate;
                unusable ??= candidate;
            }
            throw new InvalidOperationException(unusable is null
                ? $"Could not find {file} on Ntilde's PATH."
                : $"Could not find an executable {file} on Ntilde's PATH. {unusable} exists but is not executable.");
        }

        // Ask the OS rather than testing mode bits: which bits apply depends on the user, groups and ACLs.
        private static bool CanExecute(string file)
        {
            const int executeAccess = 1; // X_OK
            return Access(Encoding.UTF8.GetBytes(file + '\0'), executeAccess) == 0;
        }

        [DllImport("libc", EntryPoint = "access")]
        private static extern int Access(byte[] path, int mode);

        public static async Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string directory,
            CancellationToken cancellationToken,
            string? input = null,
            IReadOnlyDictionary<string, string>? environment = null,
            int outputLimit = 65536)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputLimit);
            cancellationToken.ThrowIfCancellationRequested();

            var searchPath = ToolPath;
            var startInfo = new ProcessStartInfo
            {
                FileName = ResolveTool(executable, searchPath),
                WorkingDirectory = Path.GetFullPath(directory),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            startInfo.Environment["PATH"] = searchPath;
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            // Each worktree must discover its own Git index, including when a child tool invokes Git.
            foreach (var name in GitRepositoryVariables)
            {
                startInfo.Environment.Remove(name);
            }

            if (environment is not null)
            {
                foreach (var (name, value) in environment)
                {
                    startInfo.Environment[name] = value;
                }
            }

            // Tools such as OpenCode consult PWD even when the OS starts them in the right directory.
            startInfo.Environment["PWD"] = startInfo.WorkingDirectory;

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Could not start {executable}.");
            using var outputReader = process.StandardOutput;
            using var errorReader = process.StandardError;
            var output = ReadTailAsync(outputReader, outputLimit, cancellationToken);
            var error = ReadTailAsync(errorReader, outputLimit, cancellationToken);
            var writeInput = WriteInputAsync(process.StandardInput.BaseStream, input, cancellationToken);
            var exit = process.WaitForExitAsync(cancellationToken);
            try
            {
                await Task.WhenAll(output, error, writeInput, exit).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await TryKillAsync(process).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }

            var stdout = await output.ConfigureAwait(false);
            var stderr = await error.ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, stdout.Text, stderr.Text, stdout.Truncated || stderr.Truncated);
        }

        private static async Task WriteInputAsync(Stream stream, string? input, CancellationToken cancellationToken)
        {
            using (stream)
            {
                if (input is null)
                {
                    return;
                }

                try
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(input), cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // Early process exit can close stdin. Its status and captured output explain why.
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }

        private static async Task<(string Text, bool Truncated)> ReadTailAsync(
            StreamReader reader, int limit, CancellationToken cancellationToken)
        {
            var tail = ArrayPool<char>.Shared.Rent(Math.Min(limit, 4096));
            var buffer = ArrayPool<char>.Shared.Rent(Math.Min(4096, limit));
            try
            {
                var count = 0;
                var next = 0;
                var truncated = false;
                int read;
                while ((read = await reader.ReadAsync(
                    buffer.AsMemory(0, Math.Min(4096, limit)), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (tail.Length < limit && count + read > tail.Length)
                    {
                        var larger = ArrayPool<char>.Shared.Rent(Math.Min(limit, Math.Max(count + read, tail.Length * 2)));
                        tail.AsSpan(0, count).CopyTo(larger);
                        ArrayPool<char>.Shared.Return(tail, clearArray: true);
                        tail = larger;
                    }
                    var beforeWrap = Math.Min(read, limit - next);
                    buffer.AsSpan(0, beforeWrap).CopyTo(tail.AsSpan(next));
                    buffer.AsSpan(beforeWrap, read - beforeWrap).CopyTo(tail);
                    next = (next + read) % limit;
                    truncated |= read > limit - count;
                    count += Math.Min(read, limit - count);
                }

                var text = truncated
                    ? string.Concat(tail.AsSpan(next, limit - next), tail.AsSpan(0, next))
                    : new string(tail, 0, count);
                return (text, truncated);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer, clearArray: true);
                ArrayPool<char>.Shared.Return(tail, clearArray: true);
            }
        }

        private static async Task TryKillAsync(Process process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or AggregateException)
            {
                // It may already have exited or a descendant may have exited during enumeration.
            }

            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
            {
                // Bound cleanup time if the OS could not terminate the process.
            }
        }
    }
}
