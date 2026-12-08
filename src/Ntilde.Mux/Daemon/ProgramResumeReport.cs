using System.Globalization;
using System.Text;
using Ntilde.Mux.Contracts;

namespace Ntilde.Mux.Daemon;

/// <summary>A verified OSC 7577 report. A null argv clears the reporting process's record.</summary>
internal sealed record ProgramResumeReport(int Pid, long Timestamp, string[]? Argv, string? WorkingDirectory,
    MuxPendingQuestion? Question = null, bool ClearQuestion = false)
{
    internal const string TokenVariable = "OSC7577_TOKEN";
    private const int MaxBodyLength = 8192;
    private const int WindowSeconds = 60;
    private const string MacField = ":mac=";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static ProgramResumeReport? Parse(string body, string token, long now)
    {
        int macOffset = body.Length - MacField.Length - Sha256.HashSizeInBytes * 2;
        if (body.Length > MaxBodyLength || macOffset <= 0 ||
            !body.AsSpan(macOffset).StartsWith(MacField, StringComparison.Ordinal))
            return null;

        ReadOnlySpan<char> mac = body.AsSpan(macOffset + MacField.Length);
        foreach (char c in mac)
            if (!(char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')) return null;

        // UTF-8 reproduces the received ASCII body exactly. Non-ASCII pairs are rejected below.
        byte[] expected = Sha256.Hash(Encoding.UTF8.GetBytes(string.Concat(body.AsSpan(0, macOffset), ":", token)));
        byte[] actual = Convert.FromHexString(mac);
        int difference = 0;
        for (int i = 0; i < expected.Length; i++) difference |= expected[i] ^ actual[i];
        if (difference != 0) return null;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        bool valid = true;
        foreach (string pair in body[..macOffset].Split(':'))
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0)
            {
                valid = false;
                continue;
            }

            string key = pair[..equals];
            string value = pair[(equals + 1)..];
            if (key == "mac" || !key.All(c => c is >= 'a' and <= 'z') ||
                !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ',' or '+' or '/' or '=' or '-'))
            {
                valid = false;
                continue;
            }
            if (!fields.TryAdd(key, value))
            {
                // An ambiguous owner or timestamp cannot be used even to clear a record.
                if (key is "pid" or "time") return null;
                valid = false;
            }
        }

        string? pidText = fields.GetValueOrDefault("pid");
        string? timeText = fields.GetValueOrDefault("time");
        if (!IsPositiveDecimal(pidText) ||
            !int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
            !IsPositiveDecimal(timeText) ||
            !long.TryParse(timeText, NumberStyles.None, CultureInfo.InvariantCulture, out long time) ||
            time < now - WindowSeconds || time > now + WindowSeconds)
            return null;

        var clear = new ProgramResumeReport(pid, time, null, null);
        if (!valid || fields.ContainsKey("clear")) return clear;

        if (fields.TryGetValue("need", out string? needs) &&
            needs.Split(',').Any(key => key is not ("pid" or "time" or "mac" or "argv" or "cwd" or "clear" or "need" or "qstate" or "qid" or "question")))
            return clear;

        if (!fields.TryGetValue("argv", out string? encodedArgv)) return clear;
        string[] argv = encodedArgv.Split(',');
        if (argv.Length > 17) return clear;
        for (int i = 0; i < argv.Length; i++)
        {
            string? decoded = Decode(argv[i]);
            if (decoded is null) return clear;
            argv[i] = decoded;
        }

        string? cwd = null;
        if (fields.TryGetValue("cwd", out string? encodedCwd))
        {
            cwd = Decode(encodedCwd);
            if (!SessionWorkingDirectory.IsAbsolute(cwd)) return clear;
        }

        string? questionState = fields.GetValueOrDefault("qstate");
        if (questionState == "pending" &&
            Guid.TryParseExact(fields.GetValueOrDefault("qid"), "D", out Guid id) && id != Guid.Empty &&
            fields.TryGetValue("question", out string? encodedQuestion) &&
            Decode(encodedQuestion)?.Trim() is { Length: > 0 and <= MuxPendingQuestion.MaxTextLength } text)
        {
            return new ProgramResumeReport(pid, time, argv, cwd, new MuxPendingQuestion(id, text));
        }

        bool clearQuestion = questionState == "clear" && !fields.ContainsKey("qid") && !fields.ContainsKey("question");
        return new ProgramResumeReport(pid, time, argv, cwd, ClearQuestion: clearQuestion);
    }

    private static bool IsPositiveDecimal(string? text) =>
        text is { Length: > 0 } && text[0] is >= '1' and <= '9';

    private static string? Decode(string field)
    {
        if (field.IndexOfAny(['_', '.', '-']) >= 0) return null;
        if (field.Length % 4 != 0)
        {
            if (field.Contains('=')) return null;
            field = field.PadRight((field.Length + 3) & ~3, '=');
        }
        try
        {
            string decoded = StrictUtf8.GetString(Convert.FromBase64String(field));
            return decoded.Any(char.IsControl) ? null : decoded;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }
}
