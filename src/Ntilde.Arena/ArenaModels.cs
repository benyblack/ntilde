namespace Ntilde.Arena;

public enum ArenaAgent { ClaudeCode, Codex, OpenCode }

public sealed record ArenaRequest(
    string Repository,
    string TaskDescription,
    IReadOnlyList<ArenaAgent> Agents,
    string TestDirectory,
    string TestCommand,
    TimeSpan Timeout,
    bool Blind,
    string? RefereeDirectory = null);

public sealed record ArenaProgress(string Label, string Status);
public sealed record ArenaCandidate(string Label, ArenaAgent? Agent, string Diff, string? Error, bool CanApply);
public sealed record ArenaCheck(string Target, string Suite, string Outcome, string Details);

public sealed class ArenaSetupException : Exception
{
    public ArenaSetupException() { }
    public ArenaSetupException(string message) : base(message) { }
    public ArenaSetupException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class ArenaCleanupException : Exception
{
    public ArenaCleanupException() { }
    public ArenaCleanupException(string message) : base(message) { }
    public ArenaCleanupException(string message, Exception innerException) : base(message, innerException) { }
}

internal interface IArenaAgentRunner
{
    Task RunAsync(ArenaAgent agent, string directory, string prompt, CancellationToken cancellationToken);
}

internal sealed record Submission(string Label, ArenaAgent Agent, GitPatch? Patch, string? Error);
