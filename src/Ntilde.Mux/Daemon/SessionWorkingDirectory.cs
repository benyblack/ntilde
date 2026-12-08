using System.Runtime.InteropServices;
using System.Text;
using Ntilde.Pty;

namespace Ntilde.Mux.Daemon;

internal static class SessionWorkingDirectory
{
    internal static string? Read(HeadlessTerminalSession session)
    {
        // A shell may change directories without emitting OSC 7. On Unix the PTY's original
        // child gives us its real cwd, even while a foreground command is running in that shell.
        if (session.Inner is ITerminalNativeChildWaitObservation child
            && child.ReadNativeChildWaitObservation() is { NativeWaitObserved: false } live)
        {
            string? actual = ReadProcessDirectory(live.OriginalChildPid);
            if (IsAbsolute(actual) && child.ReadNativeChildWaitObservation() == live)
                return actual;
        }

        string? reported = session.Cwd;
        return IsAbsolute(reported) ? reported : session.StartingDirectory;
    }

    internal static bool IsAbsolute(string? path) =>
        !string.IsNullOrEmpty(path) && path.IndexOf('\0') < 0 && Path.IsPathFullyQualified(path);

    internal static string? ReadProcessDirectory(int pid)
    {
        if (OperatingSystem.IsLinux())
        {
            try { return new DirectoryInfo($"/proc/{pid}/cwd").LinkTarget; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        return OperatingSystem.IsMacOS() ? ReadMacDirectory(pid) : null;
    }

    private static string? ReadMacDirectory(int pid)
    {
        // <sys/proc_info.h>: proc_vnodepathinfo contains cwd and root vnode_info_path records.
        // Each record starts with a 152-byte vnode_info followed by MAXPATHLEN bytes on Darwin.
        const int ProcPidVnodePathInfo = 9;
        const int VnodeInfoSize = 152;
        const int MaxPathLength = 1024;
        Span<byte> data = stackalloc byte[2 * (VnodeInfoSize + MaxPathLength)];
        if (proc_pidinfo(pid, ProcPidVnodePathInfo, 0, ref MemoryMarshal.GetReference(data), data.Length) != data.Length)
            return null;

        ReadOnlySpan<byte> path = data.Slice(VnodeInfoSize, MaxPathLength);
        int end = path.IndexOf((byte)0);
        return end > 0 ? Encoding.UTF8.GetString(path[..end]) : null;
    }

    [DllImport("/usr/lib/libproc.dylib", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int proc_pidinfo(int pid, int flavor, ulong arg, ref byte buffer, int bufferSize);
}
