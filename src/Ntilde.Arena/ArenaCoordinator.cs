using System.ComponentModel;

namespace Ntilde.Arena;

/// <summary>Runs independent proposals, then serially checks the same base plus each patch combination.</summary>
public sealed class ArenaCoordinator
{
    private readonly IArenaAgentRunner _runner;

    public ArenaCoordinator() : this(new CliAgentRunner()) { }

    internal ArenaCoordinator(IArenaAgentRunner runner) => _runner = runner;

    public async Task<ArenaReview> RunAsync(ArenaRequest request, IProgress<ArenaProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        request = Validate(request);
        var agents = request.Agents.ToArray();
        if (request.Blind) Random.Shared.Shuffle(agents);

        string head;
        try
        {
            head = await GitWorkspace.GetCleanHeadAsync(request.Repository, cancellationToken).ConfigureAwait(false);
            if (!await GitWorkspace.HasTestTreeAsync(request.Repository, head, request.TestDirectory, cancellationToken)
                .ConfigureAwait(false))
                throw new ArenaSetupException("Choose a test folder tracked in the current Git commit.");
        }
        catch (Exception ex) when (IsRunError(ex))
        {
            throw new ArenaSetupException("Choose a clean local Git repository root with a commit. Check that Git is on PATH.", ex);
        }

        // Freeze the referee before any agent can run. Neither its path nor its contents
        // belongs in the shared prompt, participant worktrees or Git object database.
        var referee = string.IsNullOrWhiteSpace(request.RefereeDirectory) ? null
            : await RefereeSuite.LoadAsync(request.RefereeDirectory, request.Repository, request.TestDirectory,
                cancellationToken).ConfigureAwait(false);

        var root = Directory.CreateTempSubdirectory("ntilde-arena-");
        try
        {
            var run = new Run(request, head, root.FullName, progress);
            var prompt = $"""
                Work only in this detached Git worktree. Do not commit, push, change branches or touch other worktrees.
                Implement the requested change. Supply a regression test that fails on the original code and passes with the fix.
                Add new test files only under {request.TestDirectory}/. Do not edit or remove existing tests, change test
                configuration or weaken checks. Keep implementation changes outside that folder. Each test must work
                independently against the original public interface. Do not identify your tool or model in the changes.
                The verification command from the repository root is: {request.TestCommand}

                Task:
                {request.TaskDescription}
                """;
            var tasks = agents.Select((agent, index) => run.ProposeAsync(_runner,
                ((char)('A' + index)).ToString(), agent, prompt, cancellationToken));
            var submissions = await Task.WhenAll(tasks).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var checks = await run.CompareAsync(submissions, referee, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new ArenaReview(request.Repository, head, submissions, checks, request.Blind);
        }
        finally
        {
            // Never recurse into an unknown directory if Git couldn't remove one of its worktrees.
            if (!root.EnumerateFileSystemInfos().Any()) root.Delete();
        }
    }

    private static ArenaRequest Validate(ArenaRequest request)
    {
        if (request.Agents is not { Count: >= 2 and <= 3 } ||
            request.Agents.Distinct().Count() != request.Agents.Count || !request.Agents.All(Enum.IsDefined))
            throw new ArenaSetupException("Choose at least two different agents.");
        if (string.IsNullOrWhiteSpace(request.TaskDescription) || string.IsNullOrWhiteSpace(request.TestCommand)
            || request.TestCommand.Contains('\0') || request.TaskDescription.Contains('\0'))
            throw new ArenaSetupException("Enter a task and the command to run the tests.");
        if (request.Timeout <= TimeSpan.Zero || request.Timeout > TimeSpan.FromHours(2))
            throw new ArenaSetupException("Use a positive timeout of at most 120 minutes.");
        if (!Directory.Exists(request.Repository))
            throw new ArenaSetupException("Choose an existing repository folder.");
        var repository = Path.GetFullPath(request.Repository);
        var folder = request.TestDirectory?.Trim().Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(folder))
            throw new ArenaSetupException("Specify the test folder relative to the repository.");
        var current = repository;
        foreach (var segment in folder.Split('/'))
        {
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                segment.Equals(".git", StringComparison.OrdinalIgnoreCase) || segment.Any(char.IsControl) ||
                segment.IndexOfAny([':', '*', '?', '[', ']']) >= 0)
                throw new ArenaSetupException("Use a relative test folder without traversal, wildcards or Git metadata.");
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current) || File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new ArenaSetupException("Choose an existing test folder in the repository without symbolic links.");
        }
        return request with { Repository = repository, TestDirectory = folder };
    }

    private static bool IsRunError(Exception error) =>
        error is IOException or InvalidOperationException or UnauthorizedAccessException or Win32Exception;

    private sealed class Run(ArenaRequest request, string head, string root, IProgress<ArenaProgress>? progress)
    {
        public async Task<Submission> ProposeAsync(IArenaAgentRunner runner, string label, ArenaAgent agent,
            string prompt, CancellationToken token)
        {
            progress?.Report(new(label, "Preparing worktree"));
            try
            {
                var patch = await InWorkspaceAsync(async (directory, ct) =>
                {
                    progress?.Report(new(label, "Working"));
                    await runner.RunAsync(agent, directory, prompt, ct).ConfigureAwait(false);
                    progress?.Report(new(label, "Collecting changes"));
                    return await GitWorkspace.CaptureAsync(directory, head, request.TestDirectory, ct).ConfigureAwait(false);
                }, token).ConfigureAwait(false);

                string? error = patch.Implementation.Length == 0 ? "No implementation changes."
                    : patch.Tests.Length == 0 ? "No new tests supplied." : null;
                progress?.Report(new(label, error ?? "Ready"));
                return new(label, agent, patch, error);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                progress?.Report(new(label, "Timed out"));
                return new(label, agent, null, "Agent timed out.");
            }
            catch (Exception ex) when (IsRunError(ex))
            {
                progress?.Report(new(label, "Failed"));
                return new(label, agent, null, ex.Message);
            }
        }

        public async Task<IReadOnlyList<ArenaCheck>> CompareAsync(Submission[] submissions, RefereeSuite? referee,
            CancellationToken token)
        {
            // No generated tests share a worktree with one another. Only the implementation
            // varies by row, only the additive test patch varies by column.
            var results = new List<ArenaCheck>();
            Submission?[] targets = [null, .. submissions];
            var suites = new List<(string Name, Submission? Author, RefereeSuite? Referee)> { ("Original", null, null) };
            foreach (var submission in submissions)
                suites.Add((submission.Label, submission, null));
            if (referee != null) suites.Add(("Referee", null, referee));

            foreach (var target in targets)
            {
                var row = target?.Label ?? "Base";
                foreach (var (column, author, hidden) in suites)
                {
                    token.ThrowIfCancellationRequested();
                    if ((target != null && string.IsNullOrEmpty(target.Patch?.Implementation)) ||
                        (author != null && string.IsNullOrEmpty(author.Patch?.Tests)))
                    {
                        results.Add(new(row, column, "N/A", "Missing implementation or test patch."));
                        continue;
                    }
                    progress?.Report(new("Arena", $"Checking {row} with {column} tests"));
                    results.Add(await CheckAsync(row, column, target?.Patch?.Implementation, author?.Patch?.Tests, hidden, token)
                        .ConfigureAwait(false));
                }
            }
            return results.AsReadOnly();
        }

        private async Task<ArenaCheck> CheckAsync(string row, string column, string? implementation, string? tests,
            RefereeSuite? referee, CancellationToken token)
        {
            try
            {
                var result = await InWorkspaceAsync(async (directory, ct) =>
                {
                    if (implementation != null)
                        await GitWorkspace.ApplyAsync(directory, implementation, ct).ConfigureAwait(false);
                    if (tests != null)
                        await GitWorkspace.ApplyAsync(directory, tests, ct).ConfigureAwait(false);

                    if (referee != null)
                        await referee.InstallAsync(directory, request.TestDirectory, ct).ConfigureAwait(false);

                    // Only the user's verification command is shell code. Task text, labels and
                    // worktree paths never become part of it.
                    return OperatingSystem.IsWindows()
                        ? await ProcessRunner.RunAsync("powershell.exe",
                            ["-NoProfile", "-NonInteractive", "-Command",
                             "$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\n" +
                             request.TestCommand], directory, ct).ConfigureAwait(false)
                        : await ProcessRunner.RunAsync("/bin/sh", ["-c", request.TestCommand], directory, ct).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
                var note = result.Truncated ? " (output truncated)" : string.Empty;
                return new(row, column, result.ExitCode == 0 ? "Pass" : "Fail",
                    $"Exit {result.ExitCode}{note}\n{result.Output}\n{result.Error}".TrimEnd());
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return new(row, column, "Timeout", "Verification timed out.");
            }
            catch (Exception ex) when (IsRunError(ex))
            {
                return new(row, column, "Error", ex.Message);
            }
        }

        private async Task<T> InWorkspaceAsync<T>(Func<string, CancellationToken, Task<T>> action, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(request.Timeout);
            var directory = Path.Combine(root, Path.GetRandomFileName());
            await GitWorkspace.AddAsync(request.Repository, head, directory, timeout.Token).ConfigureAwait(false);
            try
            {
                return await action(directory, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                // A cancelled or timed-out participant still owns a worktree.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                await GitWorkspace.CleanupAsync(request.Repository, directory, cleanup.Token).ConfigureAwait(false);
            }
        }
    }
}
