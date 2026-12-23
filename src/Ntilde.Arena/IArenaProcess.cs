using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Ntilde.Arena;

/// <summary>One command and its descendants. Ownership begins before the command can spawn helpers.</summary>
internal interface IArenaProcess : IDisposable
{
    Stream StandardInput { get; }
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    int ExitCode { get; }
    void Terminate();
}

// Both spawn APIs retain raw handle values across several native calls. Keep each
// SafeHandle referenced until the child has inherited its endpoints.
internal ref struct ArenaHandleLease
{
    private SafeHandleMarshaller<SafeHandle>.ManagedToUnmanagedIn _marshaller;

    public ArenaHandleLease(SafeHandle handle) => _marshaller.FromManaged(handle);
    public nint Value => _marshaller.ToUnmanaged();
    public void Dispose() => _marshaller.Free();
}
