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
