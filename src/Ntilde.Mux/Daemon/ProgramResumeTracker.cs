using System.Diagnostics;
using System.Runtime.InteropServices;
using Ntilde.Mux.Contracts;
using Ntilde.Pty;

namespace Ntilde.Mux.Daemon;

/// <summary>Receives authenticated reports on the parse thread and checks process ownership on the daemon checkpoint.</summary>
internal sealed class ProgramResumeTracker
{
    private const int MaxPendingReports = 32;
    private const int MaxOwners = 16;
    private readonly ProgramResumePolicy _policy;
    private readonly Func<int, int, long?> _readProcessToken;
    private readonly SavedProgramResume? _restoredProgram;
    private readonly Queue<ProgramResumeReport> _pending = new();
    private readonly Dictionary<int, Owner> _owners = new();
    private long _sequence;
    private int _restoreConfirmed;
    private MuxPendingQuestion? _pendingQuestion;

    internal ProgramResumeTracker(ProgramResumePolicy policy, Func<int, int, long?>? readProcessToken = null,
        SavedProgramResume? restoredProgram = null)
    {
        _policy = policy;
        _readProcessToken = readProcessToken ?? ReadProcessToken;
        _restoredProgram = restoredProgram;
    }

    internal bool RestoreConfirmed => Volatile.Read(ref _restoreConfirmed) != 0;
    internal MuxPendingQuestion? PendingQuestion => Volatile.Read(ref _pendingQuestion);

    // Guid.NewGuid draws on the OS CSPRNG on the supported platforms. Two GUIDs leave 244 random bits.
    internal string Token { get; } = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    internal void Receive(string body)
    {
        if (ProgramResumeReport.Parse(body, Token, DateTimeOffset.UtcNow.ToUnixTimeSeconds()) is not { } report)
            return;

        lock (_pending)
        {
            if (_pending.Count == MaxPendingReports) _pending.Dequeue();
            _pending.Enqueue(report);
        }
    }

    internal SavedProgramResume? Capture(HeadlessTerminalSession session)
    {
        if (session.Inner is ITerminalNativeChildWaitObservation child &&
            child.ReadNativeChildWaitObservation() is { NativeWaitObserved: false } live)
        {
            var result = Capture(live.OriginalChildPid, session.StartingDirectory);
            if (child.ReadNativeChildWaitObservation() == live) return result;
        }

        Volatile.Write(ref _pendingQuestion, null);
        return null;
    }

    // Called only during serialized snapshot writes.
    internal SavedProgramResume? Capture(int childPid, string? startingDirectory)
    {
        ProgramResumeReport[] reports;
        lock (_pending)
        {
            reports = _pending.ToArray();
            _pending.Clear();
        }

        foreach ((int pid, Owner owner) in _owners)
            if (_readProcessToken(pid, childPid) != owner.StartToken) _owners.Remove(pid);

        bool confirmsRestore = false;
        foreach (ProgramResumeReport report in reports)
        {
            if (_readProcessToken(report.Pid, childPid) is not long token) continue;
            if (_owners.TryGetValue(report.Pid, out Owner? owner))
            {
                if (report.Timestamp < owner.Timestamp) continue;
            }
            else if (_owners.Count >= MaxOwners)
            {
                continue;
            }

            SavedProgramResume? saved = null;
            if (report.Argv is { } argv)
            {
                string? cwd = report.WorkingDirectory ?? SessionWorkingDirectory.ReadProcessDirectory(report.Pid) ?? startingDirectory;
                if (cwd is not null) saved = _policy.Match(argv, cwd);
            }
            if (saved is not null && IsSameProgram(saved, _restoredProgram)) confirmsRestore = true;

            MuxPendingQuestion? question = null;
            if (saved is not null && !report.ClearQuestion)
            {
                question = report.Question;
                // Pi's own resume reports can arrive between extension reports.
                if (question is null && IsSameProgram(saved, owner?.Record)) question = owner?.Question;
            }

            _owners[report.Pid] = new Owner(token, report.Timestamp, ++_sequence, saved, question);
        }

        Owner? latest = _owners.Values.Where(owner => owner.Record is not null).MaxBy(owner => owner.Sequence);
        Volatile.Write(ref _pendingQuestion, latest?.Question);
        if (confirmsRestore)
            Volatile.Write(ref _restoreConfirmed, 1);
        return latest?.Record;
    }

    private static bool IsSameProgram(SavedProgramResume current, SavedProgramResume? previous) =>
        previous is not null && current.RuleId == previous.RuleId && current.SessionId == previous.SessionId;

    private static long? ReadProcessToken(int pid, int childPid)
    {
        // A forkpty child leads a new Unix session. Its interactive job groups share its session id.
        if (childPid <= 0 || getsid(pid) != childPid) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            long? token = MuxDiscovery.GetProcessStartToken(process);
            return token.HasValue && !process.HasExited && getsid(pid) == childPid ? token : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private sealed record Owner(long StartToken, long Timestamp, long Sequence, SavedProgramResume? Record,
        MuxPendingQuestion? Question);

    [DllImport("libc", ExactSpelling = true)]
    private static extern int getsid(int pid);
}
