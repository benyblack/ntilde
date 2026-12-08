using System.Security.Cryptography;
using System.Text;
using Ntilde.Mux.Contracts;
using Ntilde.Mux.Daemon;
using Ntilde.VT;

namespace Ntilde.Mux.Tests.Daemon;

public sealed class ProgramResumeTests
{
    private const string Token = "dummy-token-replace-me";
    private const long Now = 1795543200;
    private static readonly Guid ProgramId = Guid.Parse("36f36448-668a-4f2c-a932-124ae711e18a");

    [Fact]
    public void Authenticates_exact_body_and_rejects_replayed_or_malformed_envelopes()
    {
        const string clear = "pid=74877:time=1795543200:clear=1";
        const string digest = "c30603369f98fef581a4098be889175b0c74f0641e49f8b25f4326cb38f97c93";
        // Pinned protocol example, including the separator between the body and token.
        string body = $"{clear}:mac={digest}";
        Assert.Equal(Sign(clear, Token), body);
        Assert.Equal(new ProgramResumeReport(74877, Now, null, null), ProgramResumeReport.Parse(body, Token, Now));
        Assert.Null(ProgramResumeReport.Parse(body, "different-token", Now));
        Assert.Null(ProgramResumeReport.Parse(body.Replace("clear=1", "clear=0", StringComparison.Ordinal), Token, Now));
        Assert.Null(ProgramResumeReport.Parse(body, Token, Now + 61));
        Assert.Null(ProgramResumeReport.Parse(body, Token, Now - 61));
        Assert.Null(ProgramResumeReport.Parse(body + ":ignored=1", Token, Now));
        Assert.Null(ProgramResumeReport.Parse(Sign(clear + ":pid=1", Token), Token, Now));
    }

    [Fact]
    public void Decodes_complete_reports_and_clears_an_authenticated_rejection()
    {
        string cwd = Path.GetTempPath();
        string data = $"pid=74:time={Now}:argv={Encode("pi")},{Encode("--session")},{Encode(ProgramId.ToString("D"))}:cwd={Encode(cwd)}";
        var report = Assert.IsType<ProgramResumeReport>(ProgramResumeReport.Parse(Sign(data, Token), Token, Now));
        Assert.Equal(new[] { "pi", "--session", ProgramId.ToString("D") }, report.Argv);
        Assert.Equal(cwd, report.WorkingDirectory);
        Assert.NotNull(ProgramResumeReport.Parse(Sign(data + ":need=pid,mac,cwd,clear", Token), Token, Now)!.Argv);

        Assert.All(new[] { ":clear=1", ":need=environment:environment=test", ":cwd=duplicate", ":invalid" }, suffix =>
            Assert.Null(ProgramResumeReport.Parse(Sign(data + suffix, Token), Token, Now)!.Argv));
        Assert.Null(ProgramResumeReport.Parse(Sign(data.Replace(Encode(cwd), Encode("relative"), StringComparison.Ordinal), Token), Token, Now)!.Argv);
        Assert.Null(ProgramResumeReport.Parse(Sign($"pid=74:time={Now}:argv={Encode("bad\0command")}", Token), Token, Now)!.Argv);
        Assert.Null(ProgramResumeReport.Parse(Sign(data + ":extra=" + new string('x', 8192), Token), Token, Now));
    }

    [Fact]
    public void Tracker_accepts_only_live_owners_and_clears_on_exit_or_newer_rejection()
    {
        string cwd = Path.GetTempPath();
        var policy = Policy(Path.Combine(cwd, "pi"));
        var live = new Dictionary<int, long> { [10] = 100, [11] = 101 };
        var tracker = new ProgramResumeTracker(policy, (pid, leader) => leader == 9 && live.TryGetValue(pid, out long start) ? start : null);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string Resume(int pid) => $"pid={pid}:time={now}:argv={Encode("pi")},{Encode("--session")},{Encode(ProgramId.ToString("D"))}:cwd={Encode(cwd)}";
        void Send(string body) => tracker.Receive(Sign(body, tracker.Token));

        Send(Resume(77));
        Assert.Null(tracker.Capture(9, null));
        Send(Resume(10));
        Assert.Equal(ProgramId, tracker.Capture(9, null)?.SessionId);
        Send($"pid=11:time={now}:clear=1");
        Send($"pid=10:time={now - 1}:clear=1");
        Assert.Equal(ProgramId, tracker.Capture(9, null)?.SessionId);
        Send($"pid=10:time={now}:argv={Encode("unknown")}");
        Assert.Null(tracker.Capture(9, null));
        Send(Resume(10));
        Assert.Equal(ProgramId, tracker.Capture(9, null)?.SessionId);
        live[10]++; // The same pid now identifies a different process.
        Assert.Null(tracker.Capture(9, null));
        Send(Resume(11));
        Assert.Equal(ProgramId, tracker.Capture(9, null)?.SessionId);
        live.Remove(11);
        Assert.Null(tracker.Capture(9, null));
    }

    [Fact]
    public void Question_reports_require_authentication_and_valid_bounded_text()
    {
        Guid questionId = Guid.NewGuid();
        string report = $"pid=74:time={Now}:argv={Encode("pi")}";
        string pending = $"{report}:qstate=pending:qid={questionId:D}";
        string question = $"{pending}:question={Encode("Can I continue?")}";
        Assert.Equal(new MuxPendingQuestion(questionId, "Can I continue?"),
            ProgramResumeReport.Parse(Sign(question, Token), Token, Now)?.Question);
        Assert.Null(ProgramResumeReport.Parse(Sign(question, "other-token"), Token, Now));

        foreach (string value in new[] { "", "  ", "control\u001b", new string('x', MuxPendingQuestion.MaxTextLength + 1) })
        {
            ProgramResumeReport invalid = Assert.IsType<ProgramResumeReport>(
                ProgramResumeReport.Parse(Sign($"{pending}:question={Encode(value)}", Token), Token, Now));
            Assert.Null(invalid.Question);
            Assert.False(invalid.ClearQuestion);
            Assert.NotNull(invalid.Argv);
        }
    }

    [Fact]
    public void Question_survives_ordinary_resume_reports_and_clears_on_answer_or_conversation_change()
    {
        string cwd = Path.GetTempPath();
        var policy = Policy(Path.Combine(cwd, "pi"));
        var restored = policy.Match(["pi", "--session", ProgramId.ToString("D")], cwd);
        bool alive = true;
        var tracker = new ProgramResumeTracker(policy, (pid, leader) => alive && pid == 10 && leader == 9 ? 100 : null, restored);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string Report(Guid programId, long timestamp) =>
            $"pid=10:time={timestamp}:argv={Encode("pi")},{Encode("--session")},{Encode(programId.ToString("D"))}:cwd={Encode(cwd)}";
        var question = new MuxPendingQuestion(Guid.NewGuid(), "Can I continue?");
        string pending = $":qstate=pending:qid={question.Id:D}:question={Encode(question.Text)}";

        void Send(string body)
        {
            tracker.Receive(Sign(body, tracker.Token));
            tracker.Capture(9, null);
        }

        Assert.Null(tracker.PendingQuestion);
        Send(Report(ProgramId, now) + pending);
        Assert.True(tracker.RestoreConfirmed);
        Send(Report(ProgramId, now));
        Send(Report(ProgramId, now - 1) + ":qstate=clear");
        Assert.Equal(question, tracker.PendingQuestion);

        Send(Report(ProgramId, now) + ":qstate=clear");
        Assert.Null(tracker.PendingQuestion);

        Send(Report(ProgramId, now) + pending);
        Guid other = Guid.NewGuid();
        Send(Report(other, now));
        Assert.Null(tracker.PendingQuestion);

        Send(Report(other, now) + pending);
        alive = false;
        tracker.Capture(9, null);
        Assert.Null(tracker.PendingQuestion);
    }

    [Fact]
    public void Restored_program_confirms_only_with_a_fresh_local_report_for_the_same_saved_session()
    {
        string cwd = Path.GetTempPath();
        string executable = Path.Combine(cwd, "pi");
        var policy = Policy(executable);
        var restored = policy.Match(["pi", "--session", ProgramId.ToString("D")], cwd);
        Assert.NotNull(restored);
        var tracker = new ProgramResumeTracker(policy, (pid, leader) => pid == 10 && leader == 9 ? 100 : null, restored);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string Report(int pid, Guid id, long timestamp) =>
            $"pid={pid}:time={timestamp}:argv={Encode("pi")},{Encode("--session")},{Encode(id.ToString("D"))}:cwd={Encode(cwd)}";

        tracker.Receive(Sign(Report(10, ProgramId, now), Token));
        tracker.Receive(Sign(Report(11, ProgramId, now), tracker.Token));
        tracker.Receive(Sign(Report(10, ProgramId, now - 61), tracker.Token));
        Guid other = Guid.NewGuid();
        tracker.Receive(Sign(Report(10, other, now), tracker.Token));
        Assert.Equal(other, tracker.Capture(9, null)?.SessionId);
        Assert.False(tracker.RestoreConfirmed);

        tracker.Receive(Sign(Report(10, ProgramId, now), tracker.Token));
        Assert.Equal(ProgramId, tracker.Capture(9, null)?.SessionId);
        Assert.True(tracker.RestoreConfirmed);
    }

    [Fact]
    public void Policy_requires_exact_argv_and_resolves_using_only_configured_executable()
    {
        string executable = Environment.ProcessPath!;
        string cwd = Path.GetTempPath();
        var policy = Policy(executable);
        string program = Path.GetFileName(executable);
        string id = ProgramId.ToString("D");
        var saved = Assert.IsType<SavedProgramResume>(policy.Match([program, "--session", id], cwd));

        Assert.Equal(new ResumeLaunch(executable, $"--session {id}", cwd), policy.Resolve(saved));
        Assert.Null(policy.Match([program, "--session", id, "--extra"], cwd));
        Assert.Null(policy.Match([program, "--session", $"../{id}"], cwd));
        Assert.Null(policy.Match([Path.Combine(cwd, program), "--session", id], cwd));
        Assert.Null(policy.Resolve(saved with { UserId = saved.UserId + 1 }));
        Assert.Null(policy.Resolve(saved with { WorkingDirectory = Path.Combine(cwd, Guid.NewGuid().ToString()) }));
        Assert.Null(Policy(executable, "resume").Resolve(saved));

        var ambiguous = ProgramResumePolicy.Create(new([
            new(executable, ["--session", "{uuid}"]),
            new(Path.Combine(cwd, program), ["--session", "{uuid}"]),
        ]), 123)!;
        Assert.Null(ambiguous.Match([program, "--session", id], cwd));
        Assert.NotNull(ambiguous.Match([executable, "--session", id], cwd));
    }

    [Fact]
    public void Osc_dispatches_only_complete_resume_reports_across_chunks()
    {
        var parser = new AnsiParser(new TerminalBuffer(80, 24)) { MaxStringSequenceChars = 64 };
        var bodies = new List<string>();
        parser.OnProgramResumeReport = bodies.Add;
        parser.Process("\x1b]7577;pid=123:");
        Assert.Empty(bodies);
        parser.Process("clear=1\x1b\\");
        parser.Process("\x1b]7577;" + new string('x', 128) + "\a");
        parser.Process("\x1b]7577;?\a");
        Assert.Equal(new[] { "pid=123:clear=1", "?" }, bodies);
    }

    internal static ProgramResumePolicy Policy(string executable, string flag = "--session") =>
        ProgramResumePolicy.Create(new([new(executable, [flag, "{uuid}"])]), 123)!;

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=');

    private static string Sign(string body, string token) =>
        $"{body}:mac={Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{body}:{token}")))}";
}
