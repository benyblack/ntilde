using System.Collections.Concurrent;
using System.Text;

namespace Ntilde.Arena;

internal sealed record GitPatch(string Implementation, string Tests);

internal static class GitWorkspace
{
    private const int PatchLimit = 16 * 1024 * 1024;
    private static readonly UTF8Encoding PatchEncoding = new(false, true);
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, OwnedWorktree> OwnedWorktrees = new(PathComparer);
    // A linked worktree keeps the old spelling after a case-only rename of its main repository. Where
    // case matters, two repositories that differ only in case merely take turns.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RegistrationGates =
        new(StringComparer.OrdinalIgnoreCase);

    // Long enough for the other agents' removals to finish first, but a stuck Git process must
    // not keep the Arena window from closing.
    private static readonly TimeSpan CleanupGateTimeout = TimeSpan.FromMinutes(2);

    private sealed record OwnedWorktree(string Repository, SemaphoreSlim Gate);

    public static async Task<string> GetCleanHeadAsync(string repository, CancellationToken token)
    {
        await RequireRootAsync(repository, token).ConfigureAwait(false);
        var head = (await GitAsync(repository, ["rev-parse", "--verify", "HEAD^{commit}"], token)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        RequireObjectId(head);
        var status = await GitAsync(repository, ["status", "--porcelain=v1", "-z", "--untracked-files=all",
            "--ignore-submodules=none"], token).ConfigureAwait(false);
        if (status.Length > 0)
            throw new InvalidOperationException("The original repository must have a clean working tree and index.");

        return head;
    }

    public static async Task<bool> HasTestTreeAsync(
        string repository, string head, string testDirectory, CancellationToken token)
    {
        RequireObjectId(head);
        var entry = await GitAsync(repository, ["ls-tree", "-z", "--full-tree", head, "--", testDirectory], token)
            .ConfigureAwait(false);
        return entry.StartsWith("040000 tree ", StringComparison.Ordinal);
    }

    public static async Task AddAsync(string repository, string head, string directory, CancellationToken token)
    {
        RequireObjectId(head);
        await RequireRootAsync(repository, token).ConfigureAwait(false);
        repository = ResolveDirectoryAliases(FullPath(repository));
        directory = WorktreePath(directory);
        var gate = await RegistrationGateAsync(repository, token).ConfigureAwait(false);

        if (GetAttributes(directory) is not null || !OwnedWorktrees.TryAdd(directory, new(repository, gate)))
            throw new InvalidOperationException($"Arena worktree path already exists: {directory}");

        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            // Git never started, so there is nothing to clean up but the reservation.
            OwnedWorktrees.TryRemove(directory, out _);
            throw;
        }

        try
        {
            try
            {
                // Killing Git during registration can strand a worktree locked as "initializing".
                // Let the metadata operation finish, then materialize files in a cancellable step.
                await GitAsync(repository, ["worktree", "add", "--detach", "--no-checkout", "--", directory, head],
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
            await GitAsync(directory, ["restore", "--source", head, "--staged", "--worktree", "--", "."], token)
                .ConfigureAwait(false);
        }
        catch
        {
            // Cancellation can arrive after Git has made the directory or registered the worktree.
            await CleanupAsync(repository, directory, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            throw;
        }
    }

    // Cleanup failures must reach the UI even when the agent or test itself was canceled.
    public static async Task CleanupAsync(
        string repository, string directory, TimeSpan timeout, TimeSpan? gateTimeout = null)
    {
        try
        {
            await RemoveAsync(repository, directory, gateTimeout ?? CleanupGateTimeout, timeout, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            throw new ArenaCleanupException(
                $"Could not remove the Arena worktree at {directory}. Check git worktree list in the original repository.", ex);
        }
    }

    public static Task RemoveAsync(string repository, string directory, CancellationToken token) =>
        RemoveAsync(repository, directory, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan, token);

    private static async Task RemoveAsync(
        string repository, string directory, TimeSpan gateTimeout, TimeSpan timeout, CancellationToken token)
    {
        repository = ResolveDirectoryAliases(FullPath(repository));
        directory = WorktreePath(directory);
        if (!OwnedWorktrees.TryGetValue(directory, out var owned) || !PathComparer.Equals(repository, owned.Repository))
            return;

        if (!await owned.Gate.WaitAsync(gateTimeout, token).ConfigureAwait(false))
            throw new InvalidOperationException("Another Arena worktree operation in this repository did not finish.");
        try
        {
            // Start the clock after the wait: removing another agent's large worktree must not
            // use up this one's time and leave it behind.
            using var limited = CancellationTokenSource.CreateLinkedTokenSource(token);
            limited.CancelAfter(timeout);
            await RemoveOwnedAsync(repository, directory, limited.Token).ConfigureAwait(false);
        }
        finally
        {
            owned.Gate.Release();
        }
    }

    // Git reads the metadata of every worktree when it adds, lists or removes one, and fails on an
    // entry that another process has only partly written or deleted. Linked worktrees share that
    // metadata with their main repository, so the common directory identifies the gate.
    internal static async Task<SemaphoreSlim> RegistrationGateAsync(string repository, CancellationToken token)
    {
        var common = (await GitAsync(repository, ["rev-parse", "--path-format=absolute", "--git-common-dir"], token)
            .ConfigureAwait(false)).TrimEnd('\r', '\n');
        common = ResolveDirectoryAliases(FullPath(common));
        return RegistrationGates.GetOrAdd(common, _ => new SemaphoreSlim(1, 1));
    }

    private static async Task RemoveOwnedAsync(string repository, string directory, CancellationToken token)
    {
        var attributes = GetAttributes(directory);
        if (attributes is { } existing &&
            (existing.HasFlag(FileAttributes.ReparsePoint) || !existing.HasFlag(FileAttributes.Directory)))
        {
            throw new InvalidOperationException($"Arena worktree path changed type: {directory}");
        }

        var entries = await GitAsync(repository, ["worktree", "list", "--porcelain", "-z"], token)
            .ConfigureAwait(false);
        var registered = entries.Split('\0').Any(entry =>
            entry.StartsWith("worktree ", StringComparison.Ordinal) &&
            PathComparer.Equals(FullPath(entry["worktree ".Length..]), directory));

        if (registered)
        {
            await GitAsync(repository, ["worktree", "remove", "--force", "--", directory], token)
                .ConfigureAwait(false);
        }
        else if (attributes is not null)
        {
            // An interrupted add may leave an unregistered checkout in our reserved directory.
            Directory.Delete(directory, recursive: true);
        }

        OwnedWorktrees.TryRemove(directory, out _);
    }

    public static async Task<GitPatch> CaptureAsync(
        string directory, string head, string testDirectory, CancellationToken token)
    {
        RequireObjectId(head);
        await RequireRootAsync(directory, token).ConfigureAwait(false);
        var testPath = ValidateTestDirectory(directory, testDirectory);
        var scratch = Directory.CreateTempSubdirectory("ntilde-arena-git-");

        try
        {
            // A temporary index captures the final working tree against the frozen base,
            // regardless of the participant's staged changes or commits.
            var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(scratch.FullName, "index") };
            await GitAsync(directory, ["read-tree", head], token, environment).ConfigureAwait(false);
            await GitAsync(directory, ["add", "-A", "--", "."], token, environment).ConfigureAwait(false);

            var changes = await GitAsync(directory,
                ["diff", "--cached", "--raw", "-z", "--no-renames", "--no-relative", "--ignore-submodules=none", head, "--"],
                token, environment, PatchLimit).ConfigureAwait(false);
            RequireAdditiveTests(changes, testPath);

            var output = Path.Combine(scratch.FullName, "patch");
            var implementation = await ReadPatchAsync(directory, head, output, $":(top,exclude,literal){testPath}",
                environment, token).ConfigureAwait(false);
            var tests = await ReadPatchAsync(directory, head, output, $":(top,literal){testPath}", environment, token)
                .ConfigureAwait(false);
            return new GitPatch(implementation, tests);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    public static async Task ApplyAsync(string directory, string patch, CancellationToken token)
    {
        await RequireRootAsync(directory, token).ConfigureAwait(false);
        if (patch.Length > 0)
            await ApplyPatchAsync(directory, patch, frozenHead: null, token).ConfigureAwait(false);
    }

    public static async Task AdoptAsync(string repository, string head, string patch, CancellationToken token)
    {
        RequireObjectId(head);
        await RequireFrozenHeadAsync(repository, head, token).ConfigureAwait(false);
        if (patch.Length > 0)
            await ApplyPatchAsync(repository, patch, head, token).ConfigureAwait(false);
    }

    private static async Task RequireFrozenHeadAsync(string repository, string head, CancellationToken token)
    {
        var current = await GetCleanHeadAsync(repository, token).ConfigureAwait(false);
        if (!string.Equals(head, current, StringComparison.Ordinal))
            throw new InvalidOperationException("The original repository moved since the Arena run started.");
    }

    private static async Task RequireRootAsync(string directory, CancellationToken token)
    {
        var prefix = await GitAsync(directory, ["rev-parse", "--show-prefix"], token).ConfigureAwait(false);
        if (prefix.TrimEnd('\r', '\n').Length != 0)
            throw new InvalidOperationException("Select the root directory of a Git working tree.");

        var insideWorktree = await GitAsync(directory, ["rev-parse", "--is-inside-work-tree"], token)
            .ConfigureAwait(false);
        if (!string.Equals(insideWorktree.TrimEnd('\r', '\n'), "true", StringComparison.Ordinal))
            throw new InvalidOperationException("Select the root directory of a Git working tree.");
    }

    private static string ValidateTestDirectory(string directory, string testDirectory)
    {
        var path = testDirectory.Replace(Path.DirectorySeparatorChar, '/');
        var components = path.Split('/');
        var current = directory;
        foreach (var component in components)
        {
            if (component.Length == 0 || component is "." or ".." ||
                component.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new InvalidOperationException("The test directory must be a relative path inside the worktree.");
            }

            current = Path.Combine(current, component);
            if (GetAttributes(current) is { } attributes &&
                (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory)))
            {
                throw new InvalidOperationException($"The test directory contains a symbolic link or a file: {path}");
            }
        }

        return path;
    }

    private static void RequireAdditiveTests(string changes, string testPath)
    {
        var entries = changes.Split('\0');
        var testPrefix = testPath + "/";
        for (var index = 0; index + 1 < entries.Length; index += 2)
        {
            var fields = entries[index].Split(' ');
            if (fields.Length != 5)
                throw new InvalidOperationException("Git returned an unsupported change entry.");

            var path = entries[index + 1];
            if (path.Equals(testPath, StringComparison.OrdinalIgnoreCase) ||
                testPrefix.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase) ||
                (path.StartsWith(testPrefix, StringComparison.OrdinalIgnoreCase) &&
                    !path.StartsWith(testPrefix, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Git change conflicts with the designated test directory: {path}");
            }

            var isTest = path.StartsWith(testPrefix, StringComparison.Ordinal);
            if (isTest && !fields[4].Equals("A", StringComparison.Ordinal))
                throw new InvalidOperationException($"Existing tests must be preserved: {path}");

            if (fields[1] is not ("000000" or "100644" or "100755"))
                throw new InvalidOperationException($"Arena patches cannot write symbolic links or submodules: {path}");
        }
    }

    private static async Task<string> ReadPatchAsync(
        string directory, string head, string output, string pathspec, Dictionary<string, string> environment,
        CancellationToken token)
    {
        await GitAsync(directory,
            ["diff", "--cached", "--binary", "--full-index", "--no-ext-diff", "--no-textconv", "--no-color",
                "--no-renames", "--no-relative", "--src-prefix=a/", "--dst-prefix=b/", $"--output={output}",
                head, "--", pathspec], token, environment).ConfigureAwait(false);

        if (new FileInfo(output).Length > PatchLimit)
            throw new InvalidOperationException("The Arena patch exceeds the 16 MiB limit.");

        try
        {
            return await File.ReadAllTextAsync(output, PatchEncoding, token).ConfigureAwait(false);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException("Git produced a text patch that is not valid UTF-8.", ex);
        }
    }

    private static async Task ApplyPatchAsync(string directory, string patch, string? frozenHead, CancellationToken token)
    {
        // Use a file so the patch bytes do not depend on the caller's console encoding.
        var scratch = Directory.CreateTempSubdirectory("ntilde-arena-patch-");
        try
        {
            var path = Path.Combine(scratch.FullName, "patch");
            await File.WriteAllTextAsync(path, patch, PatchEncoding, token).ConfigureAwait(false);
            if (frozenHead is not null)
            {
                await GitAsync(directory, ["apply", "--check", "--index", "--whitespace=nowarn", "--", path], token)
                    .ConfigureAwait(false);
                // Recheck immediately before the write, using the exact bytes that passed the dry run.
                await RequireFrozenHeadAsync(directory, frozenHead, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // Once the user's working tree starts changing, finish even on window close.
                token = CancellationToken.None;
            }
            await GitAsync(directory, ["apply", "--whitespace=nowarn", "--", path], token).ConfigureAwait(false);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static async Task<string> GitAsync(string directory, string[] arguments, CancellationToken token,
        Dictionary<string, string>? environment = null, int outputLimit = 65536)
    {
        environment ??= new Dictionary<string, string>();
        environment["GIT_NAMESPACE"] = "";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_NO_LAZY_FETCH"] = "1";
        environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        environment["GIT_LITERAL_PATHSPECS"] = "0";
        environment["GIT_GLOB_PATHSPECS"] = "0";
        environment["GIT_NOGLOB_PATHSPECS"] = "0";
        environment["GIT_ICASE_PATHSPECS"] = "0";
        string[] command = ["--no-pager", "--no-optional-locks", "-c", "core.hooksPath=/dev/null", "-c",
            "core.fsmonitor=false", "-c", "core.quotePath=true", "-c", "core.sparseCheckout=false", .. arguments];
        var result = await ProcessRunner.RunAsync("git", command, directory, token, environment: environment,
            outputLimit: outputLimit).ConfigureAwait(false);

        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Git {arguments[0]} failed: {result.Error.Trim()}");
        if (result.Truncated)
            throw new InvalidOperationException($"Git {arguments[0]} exceeded the output limit.");

        return result.Output;
    }

    private static void RequireObjectId(string head)
    {
        if (head.Length is not (40 or 64) || !head.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Arena requires a full Git commit ID.");
    }

    private static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string WorktreePath(string path)
    {
        var full = FullPath(path);
        var parent = Path.GetDirectoryName(full)
            ?? throw new InvalidOperationException("The Arena worktree needs a parent directory.");
        return Path.Combine(ResolveDirectoryAliases(parent), Path.GetFileName(full));
    }

    private static string ResolveDirectoryAliases(string path)
    {
        int remainingLinks = 40;
        return ResolveDirectoryAliases(path, ref remainingLinks);
    }

    private static string ResolveDirectoryAliases(string path, ref int remainingLinks)
    {
        // Git reports physical paths, including when a system temp directory is behind a link.
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var component in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (GetAttributes(current) is { } attributes && attributes.HasFlag(FileAttributes.ReparsePoint) &&
                Directory.ResolveLinkTarget(current, returnFinalTarget: false) is { } target)
            {
                // A link may point through another alias in its target's parent directory.
                if (remainingLinks == 0) throw new IOException("Too many directory links in the Arena path.");
                remainingLinks--;
                current = ResolveDirectoryAliases(target.FullName, ref remainingLinks);
            }
        }

        return current;
    }

    private static FileAttributes? GetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }
}
