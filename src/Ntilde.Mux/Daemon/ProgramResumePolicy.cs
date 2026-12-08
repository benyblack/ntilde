using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ntilde.Mux.Contracts;

namespace Ntilde.Mux.Daemon;

internal sealed class ProgramResumePolicy
{
    internal const string FileName = "program-resume.json";
    private const string SessionArgument = "{uuid}";
    private readonly Rule[] _rules;
    private readonly uint _uid;

    private ProgramResumePolicy(Rule[] rules, uint uid) => (_rules, _uid) = (rules, uid);

    internal static ProgramResumePolicy? Load(string directory, Action<string> log)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;

        uint uid = getuid();
        if (uid == 0 || geteuid() != uid) return null;

        try
        {
            using var file = File.OpenRead(Path.Combine(directory, FileName));
            if (file.Length > 64 * 1024) throw new JsonException("Configuration exceeds 64 KiB.");
            var config = JsonSerializer.Deserialize(file, ProgramResumeJsonContext.Default.ProgramResumeConfiguration);
            return Create(config, uid);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log($"[MuxDaemon] could not load program resume rules: {ex.Message}");
            return null;
        }
    }

    internal static ProgramResumePolicy? Create(ProgramResumeConfiguration? config, uint uid)
    {
        if (config?.Programs is not { Length: <= 64 } programs)
            throw new JsonException("Expected a Programs array with at most 64 rules.");
        if (programs.Length == 0) return null;

        var rules = new List<Rule>();
        foreach (ProgramResumeProgram? program in programs)
        {
            if (program?.Executable is not { Length: > 1 and <= 4096 } executable ||
                !SessionWorkingDirectory.IsAbsolute(executable) || executable.Any(char.IsControl) ||
                Path.GetFileName(executable).Length == 0 ||
                program.Arguments is not { Length: > 0 and <= 16 } args ||
                args.Count(arg => arg == SessionArgument) != 1 ||
                args.Any(arg => arg != SessionArgument && !IsLiteralArgument(arg)))
                throw new JsonException("Each rule needs an absolute Executable and Arguments with one {uuid}.");

            // This identifier changes whenever the user changes the executable or argument template.
            string id = Convert.ToHexString(Sha256.Hash(Encoding.UTF8.GetBytes(executable + "\0" + string.Join('\0', args))));
            if (rules.Any(rule => rule.Id == id)) throw new JsonException("Duplicate program resume rule.");
            rules.Add(new Rule(id, executable, args, Array.IndexOf(args, SessionArgument)));
        }
        return new ProgramResumePolicy(rules.ToArray(), uid);
    }

    private static bool IsLiteralArgument(string? arg) =>
        arg is { Length: > 0 and <= 256 } &&
        arg.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ',' or '/' or '=' or '-');

    internal SavedProgramResume? Match(string[] argv, string cwd)
    {
        if (!SessionWorkingDirectory.IsAbsolute(cwd)) return null;

        SavedProgramResume? result = null;
        foreach (Rule rule in _rules)
        {
            if (!rule.Matches(argv, out Guid sessionId)) continue;
            if (result is not null) return null; // An ambiguous basename must not pick an executable.
            result = new SavedProgramResume(rule.Id, sessionId, cwd, _uid);
        }
        return result;
    }

    internal ResumeLaunch? Resolve(SavedProgramResume? saved)
    {
        if (saved is null || saved.UserId != _uid || saved.SessionId == Guid.Empty ||
            !SessionWorkingDirectory.IsAbsolute(saved.WorkingDirectory) || !Directory.Exists(saved.WorkingDirectory))
            return null;

        Rule? rule = Array.Find(_rules, rule => rule.Id == saved.RuleId);
        if (rule is null || !File.Exists(rule.Executable)) return null;

        string[] args = (string[])rule.Arguments.Clone();
        args[rule.SessionArgumentIndex] = saved.SessionId.ToString("D");
        return new ResumeLaunch(rule.Executable, string.Join(' ', args), saved.WorkingDirectory);
    }

    private sealed record Rule(string Id, string Executable, string[] Arguments, int SessionArgumentIndex)
    {
        internal bool Matches(string[] argv, out Guid sessionId)
        {
            sessionId = Guid.Empty;
            if (argv.Length != Arguments.Length + 1 ||
                (argv[0] != Executable && argv[0] != Path.GetFileName(Executable)))
                return false;

            for (int i = 0; i < Arguments.Length; i++)
            {
                if (i == SessionArgumentIndex)
                {
                    if (argv[i + 1].Length != 36 ||
                        !Guid.TryParseExact(argv[i + 1], "D", out sessionId) || sessionId == Guid.Empty)
                        return false;
                }
                else if (argv[i + 1] != Arguments[i]) return false;
            }
            return true;
        }
    }

    [DllImport("libc", ExactSpelling = true)]
    private static extern uint getuid();

    [DllImport("libc", ExactSpelling = true)]
    private static extern uint geteuid();
}

internal sealed record SavedProgramResume(string RuleId, Guid SessionId, string WorkingDirectory, uint UserId);
internal sealed record ResumeLaunch(string Executable, string Arguments, string WorkingDirectory);
internal sealed record ProgramResumeConfiguration(ProgramResumeProgram?[]? Programs);
internal sealed record ProgramResumeProgram(string? Executable, string[]? Arguments);

[JsonSerializable(typeof(ProgramResumeConfiguration))]
internal sealed partial class ProgramResumeJsonContext : JsonSerializerContext;
