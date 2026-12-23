using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ntilde.Arena
{
    [SupportedOSPlatform("windows")]
    internal sealed class WindowsArenaProcess : IArenaProcess
    {
        private readonly SafeFileHandle _job;
        private readonly ProcessWaitHandle _process;

        private WindowsArenaProcess(SafeFileHandle job, ProcessWaitHandle process,
            Stream input, Stream output, Stream error, ProcessStartInfo startInfo)
        {
            _job = job;
            _process = process;
            StandardInput = input;
            StandardOutput = new StreamReader(output, startInfo.StandardOutputEncoding ?? Encoding.UTF8);
            StandardError = new StreamReader(error, startInfo.StandardErrorEncoding ?? Encoding.UTF8);
        }

        public Stream StandardInput { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }

        public int ExitCode => GetExitCodeProcess(_process.SafeWaitHandle, out var exitCode)
            ? exitCode
            : throw new Win32Exception();

        public static WindowsArenaProcess Start(ProcessStartInfo startInfo)
        {
            var job = CreateJobObject(0, null);
            ProcessWaitHandle? process = null;
            NamedPipeServerStream? input = null;
            NamedPipeServerStream? output = null;
            NamedPipeServerStream? error = null;
            try
            {
                if (job.IsInvalid)
                {
                    throw new Win32Exception();
                }

                const int extendedLimitInformation = 9;
                const uint killOnJobClose = 0x2000;
                var limits = new JobExtendedLimitInformation
                {
                    BasicLimits = new JobBasicLimitInformation { Flags = killOnJobClose },
                };
                if (!SetInformationJobObject(job, extendedLimitInformation, in limits,
                    Marshal.SizeOf<JobExtendedLimitInformation>()))
                {
                    throw new Win32Exception();
                }

                input = CreatePipe(PipeDirection.Out, out var childInput);
                using var inputEndpoint = childInput;
                output = CreatePipe(PipeDirection.In, out var childOutput);
                using var outputEndpoint = childOutput;
                error = CreatePipe(PipeDirection.In, out var childError);
                using var errorEndpoint = childError;

                using var jobHandle = new ArenaHandleLease(job);
                using var stdin = new ArenaHandleLease(inputEndpoint.SafePipeHandle);
                using var stdout = new ArenaHandleLease(outputEndpoint.SafePipeHandle);
                using var stderr = new ArenaHandleLease(errorEndpoint.SafePipeHandle);
                process = Launch(startInfo, jobHandle.Value, stdin.Value, stdout.Value, stderr.Value);
                return new WindowsArenaProcess(job, process, input, output, error, startInfo);
            }
            catch
            {
                job.Dispose();
                process?.Dispose();
                input?.Dispose();
                output?.Dispose();
                error?.Dispose();
                throw;
            }
        }

        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_process.WaitOne(0))
            {
                return;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ThreadPool.RegisterWaitForSingleObject(_process,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                completion, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                registration.Unregister(null);
            }
        }

        public void Terminate() => _job.Dispose();

        public void Dispose()
        {
            Terminate();
            _process.Dispose();
            StandardInput.Dispose();
            StandardOutput.Dispose();
            StandardError.Dispose();
        }

        private static NamedPipeServerStream CreatePipe(PipeDirection direction, out NamedPipeClientStream child)
        {
            // The parent's overlapped endpoints allow pending reads and writes to be cancelled.
            // Programs launched by Arena receive ordinary synchronous Win32 standard handles.
            var name = $"ntilde-arena-{Guid.NewGuid():N}";
            var parent = new NamedPipeServerStream(name, direction, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            NamedPipeClientStream? endpoint = null;
            try
            {
                endpoint = new NamedPipeClientStream(".", name,
                    direction == PipeDirection.In ? PipeDirection.Out : PipeDirection.In,
                    PipeOptions.None, TokenImpersonationLevel.None, HandleInheritability.Inheritable);
                endpoint.Connect(0);
                parent.WaitForConnection();
                child = endpoint;
                return parent;
            }
            catch
            {
                endpoint?.Dispose();
                parent.Dispose();
                throw;
            }
        }

        private static ProcessWaitHandle Launch(ProcessStartInfo startInfo, nint job, nint input, nint output, nint error)
        {
            const int attributeCount = 2;
            const int handleList = 0x00020002;
            const int jobList = 0x0002000D;
            const uint extendedStartupInfoPresent = 0x00080000;
            const uint createUnicodeEnvironment = 0x00000400;
            const uint createNoWindow = 0x08000000;
            const uint useStandardHandles = 0x00000100;

            var commandLine = new StringBuilder().Append('"').Append(startInfo.FileName).Append('"');
            foreach (var argument in startInfo.ArgumentList)
            {
                commandLine.Append(' ');
                AppendArgument(commandLine, argument);
            }
            // CreateProcessW requires a writable, NUL-terminated command line.
            var commandBuffer = new char[commandLine.Length + 1];
            commandLine.CopyTo(0, commandBuffer, 0, commandLine.Length);

            var environment = new StringBuilder();
            foreach (var (name, value) in startInfo.Environment.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (value is not null)
                {
                    environment.Append(name).Append('=').Append(value).Append('\0');
                }
            }
            environment.Append('\0');

            nint size = 0;
            InitializeProcThreadAttributeList(0, attributeCount, 0, ref size);
            if (size == 0)
            {
                throw new Win32Exception();
            }

            var attributes = Marshal.AllocHGlobal(size);
            try
            {
                if (!InitializeProcThreadAttributeList(attributes, attributeCount, 0, ref size))
                {
                    throw new Win32Exception();
                }

                nint handles = 0;
                try
                {
                    // Attribute values must remain alive until the list is deleted.
                    handles = Marshal.AllocHGlobal(4 * IntPtr.Size);
                    Marshal.WriteIntPtr(handles, input);
                    Marshal.WriteIntPtr(handles, IntPtr.Size, output);
                    Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, error);
                    Marshal.WriteIntPtr(handles, 3 * IntPtr.Size, job);
                    // Associate the job at creation and pass only the three child pipe handles.
                    if (!UpdateProcThreadAttribute(attributes, 0, handleList, handles, 3 * IntPtr.Size, 0, 0)
                        || !UpdateProcThreadAttribute(attributes, 0, jobList, handles + 3 * IntPtr.Size, IntPtr.Size, 0, 0))
                    {
                        throw new Win32Exception();
                    }

                    var startupInfo = new StartupInfoEx
                    {
                        StartupInfo = new StartupInfo
                        {
                            Size = Marshal.SizeOf<StartupInfoEx>(),
                            Flags = useStandardHandles,
                            StandardInput = input,
                            StandardOutput = output,
                            StandardError = error,
                        },
                        Attributes = attributes,
                    };
                    if (!CreateProcess(startInfo.FileName, commandBuffer, 0, 0, true,
                        createNoWindow | createUnicodeEnvironment | extendedStartupInfoPresent,
                        environment.ToString(), startInfo.WorkingDirectory, in startupInfo, out var process))
                    {
                        throw new Win32Exception();
                    }

                    using var thread = new SafeWaitHandle(process.Thread, ownsHandle: true);
                    return new ProcessWaitHandle(process.Process);
                }
                finally
                {
                    DeleteProcThreadAttributeList(attributes);
                    Marshal.FreeHGlobal(handles);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(attributes);
            }
        }

        private static void AppendArgument(StringBuilder commandLine, string argument)
        {
            if (argument.Length > 0 && !argument.Any(character => char.IsWhiteSpace(character) || character == '"'))
            {
                commandLine.Append(argument);
                return;
            }

            // Escape quotes and double backslashes immediately preceding a quote.
            commandLine.Append('"');
            var backslashes = 0;
            foreach (var character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }
                commandLine.Append('\\', character == '"' ? 2 * backslashes + 1 : backslashes).Append(character);
                backslashes = 0;
            }
            commandLine.Append('\\', 2 * backslashes).Append('"');
        }

        private sealed class ProcessWaitHandle : WaitHandle
        {
            public ProcessWaitHandle(nint process)
            {
                SafeWaitHandle = new SafeWaitHandle(process, ownsHandle: true);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint Flags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobExtendedLimitInformation
        {
            public JobBasicLimitInformation BasicLimits;
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public nint Reserved;
            public nint Desktop;
            public nint Title;
            public uint X;
            public uint Y;
            public uint XSize;
            public uint YSize;
            public uint XCountChars;
            public uint YCountChars;
            public uint FillAttribute;
            public uint Flags;
            public ushort ShowWindow;
            public ushort ReservedLength;
            public nint ReservedBytes;
            public nint StandardInput;
            public nint StandardOutput;
            public nint StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            public StartupInfo StartupInfo;
            public nint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public nint Process;
            public nint Thread;
            public uint ProcessId;
            public uint ThreadId;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, in JobExtendedLimitInformation information, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(nint attributes, int count, uint flags, ref nint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(nint attributes, uint flags, nint attribute, nint value, nint size,
            nint previousValue, nint returnedSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(nint attributes);

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcess(string application, [In, Out] char[] commandLine, nint processAttributes,
            nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, string environment,
            string directory, in StartupInfoEx startupInfo, out ProcessInformation process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int exitCode);
    }
}
