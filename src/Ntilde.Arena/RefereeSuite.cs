using System.ComponentModel;
using System.Text;

namespace Ntilde.Arena;

internal sealed class RefereeSuite
{
    private const int FileLimit = 256;
    private const int EntryLimit = 1024;
    private const int ByteLimit = 16 * 1024 * 1024;
    private const UnixFileMode ExecuteBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
    private const UnixFileMode DefaultFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
    private readonly RefereeFile[] _files;

    private RefereeSuite(List<RefereeFile> files) => _files = files.ToArray();

    internal static async Task<RefereeSuite> LoadAsync(
        string directory, string repository, string testDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var source = ResolveDirectory(directory, allowRootAlias: false);
            var repositoryRoot = ResolveDirectory(repository, allowRootAlias: true);
            if (Contains(source, repositoryRoot) || Contains(repositoryRoot, source))
                throw new InvalidOperationException("The referee folder and repository must be separate, non-nested folders.");

            var testRoot = RequireTestRoot(repositoryRoot, testDirectory);
            var folders = new Stack<string>();
            folders.Push(source);
            var files = new List<RefereeFile>();
            var entryCount = 0;
            var bytesLeft = ByteLimit;
            var eofProbe = new byte[1];
            while (folders.TryPop(out var folder))
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++entryCount > EntryLimit)
                        throw new InvalidOperationException("The referee folder exceeds the 1,024-entry limit.");

                    ValidateComponent(entry.Name);
                    if (!names.Add(entry.Name.Normalize(NormalizationForm.FormC)))
                        throw new InvalidOperationException("The referee folder contains conflicting file or folder names.");
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidOperationException("The referee folder cannot contain symbolic links or reparse points.");
                    if (entry is DirectoryInfo)
                    {
                        folders.Push(entry.FullName);
                        continue;
                    }

                    if (files.Count == FileLimit)
                        throw new InvalidOperationException("The referee folder exceeds the 256-file limit.");
                    var relativePath = Path.GetRelativePath(source, entry.FullName);
                    GetNewFilePath(testRoot, relativePath);

                    if (entry is not FileInfo file)
                        throw new InvalidOperationException("The referee folder must contain regular files.");
                    // Unix represents FIFOs and similar special entries as zero-length files here.
                    // Check them before opening, because opening a FIFO could block without a reader.
                    if (!OperatingSystem.IsWindows() && file.Length == 0)
                    {
                        var result = await ProcessRunner.RunAsync("/bin/sh",
                            ["-c", "test -f \"$1\"", "arena-referee", entry.FullName], source, token).ConfigureAwait(false);
                        if (result.ExitCode != 0)
                            throw new InvalidOperationException("The referee folder must contain regular files.");
                    }
                    using var input = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                        bufferSize: 4096, useAsync: true);
                    var length = input.Length;
                    if (length > bytesLeft)
                        throw new InvalidOperationException("The referee folder exceeds the 16 MiB total size limit.");
                    var contents = new byte[(int)length];
                    await input.ReadExactlyAsync(contents, token).ConfigureAwait(false);
                    if (await input.ReadAsync(eofProbe, token).ConfigureAwait(false) != 0)
                        throw new InvalidOperationException("A referee file changed while loading the suite.");
                    bytesLeft -= contents.Length;
                    var executeMode = OperatingSystem.IsWindows()
                        ? UnixFileMode.None
                        : File.GetUnixFileMode(input.SafeFileHandle) & ExecuteBits;
                    files.Add(new(relativePath, contents, executeMode));
                }
            }

            if (files.Count == 0)
                throw new InvalidOperationException("The referee folder must contain at least one new test file.");
            return new RefereeSuite(files);
        }
        catch (InvalidOperationException ex)
        {
            throw new ArenaSetupException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            throw new ArenaSetupException("Could not read the referee folder or validate its destination in the test folder.", ex);
        }
    }

    internal async Task InstallAsync(string worktree, string testDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var testRoot = RequireTestRoot(ResolveDirectory(worktree, allowRootAlias: false), testDirectory);
            foreach (var file in _files)
            {
                token.ThrowIfCancellationRequested();
                GetNewFilePath(testRoot, file.RelativePath);
            }

            foreach (var file in _files)
            {
                token.ThrowIfCancellationRequested();
                var destination = GetNewFilePath(testRoot, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous,
                };
                // Creation applies the process umask to both the default permissions and the saved execute bits.
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = DefaultFileMode | file.ExecuteMode;
                using var output = new FileStream(destination, options);
                await output.WriteAsync(file.Contents, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException)
        {
            throw new IOException("Could not install the referee suite in the test folder.", ex);
        }
    }

    private static string ResolveDirectory(string path, bool allowRootAlias)
    {
        if (!Path.IsPathFullyQualified(path) || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
            throw new InvalidOperationException("Choose an absolute folder path without traversal.");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!allowRootAlias && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("The referee and worktree folders cannot themselves be symbolic links.");
        return ResolveAliases(full);
    }

    private static string ResolveAliases(string path, int remainingLinks = 40)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        // A system ancestor such as macOS /tmp can be an alias. Resolve it before testing overlap.
        foreach (var component in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            var attributes = File.GetAttributes(current);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var target = remainingLinks > 0 ? Directory.ResolveLinkTarget(current, returnFinalTarget: false) : null;
                if (target is null)
                    throw new InvalidOperationException("Could not resolve a symbolic link in the folder path.");
                current = ResolveAliases(target.FullName, remainingLinks - 1);
            }
            else if (!attributes.HasFlag(FileAttributes.Directory))
            {
                throw new InvalidOperationException("Choose an existing folder for the referee suite.");
            }
        }
        return current;
    }

    private static bool Contains(string root, string path)
    {
        root = root.Normalize(NormalizationForm.FormC);
        path = path.Normalize(NormalizationForm.FormC);
        return string.Equals(root, path, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    private static string RequireTestRoot(string root, string testDirectory)
    {
        foreach (var component in testDirectory.Split('/', '\\'))
        {
            ValidateComponent(component);
            root = Path.Combine(root, component);
            var attributes = GetAttributes(root);
            if (attributes is null || !IsPlainDirectory(attributes.Value))
                throw new InvalidOperationException("The referee suite needs an existing test folder without symbolic links.");
        }
        return root;
    }

    private static string GetNewFilePath(string root, string relativePath)
    {
        var components = relativePath.Split(Path.DirectorySeparatorChar);
        for (var index = 0; index < components.Length; index++)
        {
            root = Path.Combine(root, components[index]);
            if (GetAttributes(root) is { } attributes
                && (index == components.Length - 1 || !IsPlainDirectory(attributes)))
            {
                throw new InvalidOperationException("A referee file path conflicts with an existing file, folder or symbolic link.");
            }
        }
        return root;
    }

    private static bool IsPlainDirectory(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static FileAttributes? GetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void ValidateComponent(string component)
    {
        // Use the portable subset of names, including on hosts that accept Windows separators or streams in names.
        if (string.IsNullOrWhiteSpace(component) || component is "." or ".."
            || component.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || component[^1] is '.' or ' ' || component.Any(char.IsControl)
            || component.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || IsDeviceName(component))
        {
            throw new InvalidOperationException("Referee paths must use safe file and folder names without Git metadata or traversal.");
        }
    }

    private static bool IsDeviceName(string component)
    {
        var extension = component.IndexOf('.');
        var stem = (extension >= 0 ? component[..extension] : component).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³'));
    }

    private sealed record RefereeFile(string RelativePath, byte[] Contents, UnixFileMode ExecuteMode);
}
