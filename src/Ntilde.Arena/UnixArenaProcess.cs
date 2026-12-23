using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Ntilde.Arena;

/// <summary>
/// Spawn directly into a private process group. A parent-side setpgid after Process.Start
/// would race exec and the command's first fork. Never signal the caller's process group.
/// </summary>
internal sealed class UnixArenaProcess : IArenaProcess
{
    private const int Interrupted = 4;
    private readonly int _pid;
    private readonly Task<int> _exit;
    private readonly Lock _exitLock = new();
    private bool _terminated;

    public Stream StandardInput { get; }
    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }
    public int ExitCode => _exit.GetAwaiter().GetResult();

    private UnixArenaProcess(int pid, Stream input, Stream output, Stream error)
    {
        _pid = pid;
        StandardInput = input;
        StandardOutput = new StreamReader(output, Encoding.UTF8);
        StandardError = new StreamReader(error, Encoding.UTF8);
        // A waiter must be available even when pipe readers occupy the thread pool.
        _exit = Task.Factory.StartNew(Reap, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public static UnixArenaProcess Start(ProcessStartInfo info)
    {
        var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        AnonymousPipeServerStream? output = null;
        AnonymousPipeServerStream? error = null;
        try
        {
            output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            int pid = Spawn(info, input, output, error);
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            return new UnixArenaProcess(pid, input, output, error);
        }
        catch
        {
            input.Dispose();
            output?.Dispose();
            error?.Dispose();
            throw;
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken) => _exit.WaitAsync(cancellationToken);

    public void Terminate()
    {
        // Reap also calls this before releasing the leader's PID. Never send a late
        // signal to a numeric group id that the kernel could already have reused.
        lock (_exitLock)
        {
            if (_terminated) return;
            _terminated = true;
            _ = Kill(-_pid, 9);
        }
    }

    private int Reap()
    {
        // WNOWAIT keeps the group leader waitable until all remaining helpers have
        // been signalled, even if they inherited a pipe and the leader has exited.
        const int byPid = 1;
        const int exited = 4;
        int noWait = OperatingSystem.IsMacOS() ? 0x20 : 0x01000000;
        var info = Marshal.AllocHGlobal(512);
        try
        {
            while (WaitId(byPid, _pid, info, exited | noWait) < 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == Interrupted) continue;
                // Another reaper may already own the PID. Do not target a recycled group.
                lock (_exitLock) _terminated = true;
                throw new Win32Exception(error);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }

        Terminate();
        int status;
        while (WaitPid(_pid, out status, 0) < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != Interrupted) throw new Win32Exception(error);
        }
        int signal = status & 0x7f;
        return signal == 0 ? (status >> 8) & 0xff : 128 + signal;
    }

    public void Dispose()
    {
        Terminate();
        StandardInput.Dispose();
        StandardOutput.Dispose();
        StandardError.Dispose();
    }

    private static int Spawn(ProcessStartInfo info, AnonymousPipeServerStream input,
        AnonymousPipeServerStream output, AnonymousPipeServerStream error)
    {
        // Darwin uses pointers for both opaque spawn types. glibc and musl store the
        // structs inline. Reserve aligned storage well above either ABI's size.
        using var native = new NativeArguments();
        var attributes = native.Allocate(1024);
        var actions = native.Allocate(1024);
        Check(InitAttributes(attributes));
        try
        {
            const short setProcessGroup = 2;
            const short closeOnExecDefault = 0x4000;
            Check(SetFlags(attributes, OperatingSystem.IsMacOS()
                ? (short)(setProcessGroup | closeOnExecDefault) : setProcessGroup));
            Check(SetGroup(attributes, 0));
            Check(InitActions(actions));
            try
            {
                Check(AddChdir(actions, native.String(info.WorkingDirectory)));
                using var stdin = new ArenaHandleLease(input.ClientSafePipeHandle);
                using var stdout = new ArenaHandleLease(output.ClientSafePipeHandle);
                using var stderr = new ArenaHandleLease(error.ClientSafePipeHandle);
                Check(AddDup(actions, stdin.Value.ToInt32(), 0));
                Check(AddDup(actions, stdout.Value.ToInt32(), 1));
                Check(AddDup(actions, stderr.Value.ToInt32(), 2));

                var argv = native.Vector(info.ArgumentList.Prepend(info.FileName));
                var env = native.Vector(info.Environment.Where(pair => pair.Value != null)
                    .Select(pair => pair.Key + "=" + pair.Value));
                Check(PosixSpawn(out int pid, native.String(info.FileName), actions, attributes, argv, env));
                return pid;
            }
            finally
            {
                _ = DestroyActions(actions);
            }
        }
        finally
        {
            _ = DestroyAttributes(attributes);
        }
    }

    private static void Check(int error)
    {
        if (error != 0) throw new Win32Exception(error);
    }

    private sealed class NativeArguments : IDisposable
    {
        private readonly List<nint> _blocks = [];

        public nint Allocate(int length)
        {
            var pointer = Marshal.AllocCoTaskMem(length);
            _blocks.Add(pointer);
            return pointer;
        }

        public nint String(string value)
        {
            if (value.Contains('\0')) throw new InvalidOperationException("Command values cannot contain NUL.");
            var pointer = Marshal.StringToCoTaskMemUTF8(value);
            _blocks.Add(pointer);
            return pointer;
        }

        public nint Vector(IEnumerable<string> values)
        {
            nint[] pointers = [.. values.Select(String), 0];
            var vector = Allocate(pointers.Length * IntPtr.Size);
            Marshal.Copy(pointers, 0, vector, pointers.Length);
            return vector;
        }

        public void Dispose()
        {
            foreach (var pointer in _blocks) Marshal.FreeCoTaskMem(pointer);
        }
    }

    [DllImport("libc", EntryPoint = "posix_spawnattr_init")]
    private static extern int InitAttributes(nint attributes);

    [DllImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    private static extern int DestroyAttributes(nint attributes);

    [DllImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    private static extern int SetFlags(nint attributes, short flags);

    [DllImport("libc", EntryPoint = "posix_spawnattr_setpgroup")]
    private static extern int SetGroup(nint attributes, int group);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    private static extern int InitActions(nint actions);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    private static extern int DestroyActions(nint actions);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static extern int AddDup(nint actions, int source, int destination);

    [DllImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np")]
    private static extern int AddChdir(nint actions, nint path);

    [DllImport("libc", EntryPoint = "posix_spawn")]
    private static extern int PosixSpawn(out int pid, nint path, nint actions, nint attributes, nint argv, nint env);

    [DllImport("libc", EntryPoint = "waitid", SetLastError = true)]
    private static extern int WaitId(int type, int pid, nint info, int options);

    [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static extern int WaitPid(int pid, out int status, int options);

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Kill(int pid, int signal);
}
