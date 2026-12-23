using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace Ntilde.Arena
{
    internal sealed class CliAgentRunner(string? toolPath = null) : IArenaAgentRunner
    {
        public async Task RunAsync(ArenaAgent agent, string directory, string prompt, CancellationToken cancellationToken)
        {
            var (executable, arguments) = CreateInvocation(agent);
            ProcessResult result;
            try
            {
                result = await ProcessRunner.RunAsync(
                    ProcessRunner.ResolveTool(executable, toolPath ?? ProcessRunner.ToolPath), arguments,
                    directory, cancellationToken, input: prompt, outputLimit: 512 * 1024)
                    .ConfigureAwait(false);
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException(
                    $"Could not start {executable}. Verify that the CLI is installed and available on Ntilde's PATH.", ex);
            }

            VerifyResult(agent, result);
        }

        internal static (string Executable, string[] Arguments) CreateInvocation(ArenaAgent agent) => agent switch
        {
            ArenaAgent.ClaudeCode => ("claude",
                ["--print", "--permission-mode", "acceptEdits", "--permission-prompts", "none",
                 "--no-session-persistence", "--verbose", "--output-format", "stream-json"]),
            ArenaAgent.Codex => ("codex",
                ["--ask-for-approval", "never", "exec", "--sandbox", "workspace-write", "--ephemeral", "--color", "never", "--json", "-"]),
            ArenaAgent.OpenCode => ("opencode", ["--standalone", "run", "--format", "json"]),
            _ => throw new ArgumentOutOfRangeException(nameof(agent)),
        };

        internal static void VerifyResult(ArenaAgent agent, ProcessResult result)
        {
            var (executable, _) = CreateInvocation(agent);
            var outcome = ReadOutcome(agent, result.Output);
            var failure = outcome switch
            {
                Outcome.Failed or Outcome.ProviderError => "reported an unsuccessful run. Check the CLI's authentication and permissions.",
                Outcome.PermissionDenied => "reported denied tool permissions. Review the CLI's tool permissions.",
                _ when result.ExitCode != 0 => string.Create(CultureInfo.InvariantCulture,
                    $"exited with code {result.ExitCode}. Check the CLI's authentication and configuration."),
                Outcome.Incomplete when result.Truncated => "produced no completion event in the retained output.",
                Outcome.Incomplete => "produced no completion event. Check the CLI version and configuration.",
                _ => null,
            };
            if (failure is not null)
            {
                // Provider messages can contain task text, tool arguments, or credential data.
                throw new InvalidOperationException($"{executable} {failure}");
            }
        }

        private static Outcome ReadOutcome(ArenaAgent agent, string output)
        {
            var outcome = Outcome.Incomplete;
            using var lines = new StringReader(output);
            while (lines.ReadLine() is { } line)
            {
                if (!line.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using var document = JsonDocument.Parse(line);
                    var value = document.RootElement;
                    var type = ReadString(value, "type");
                    outcome = agent switch
                    {
                        ArenaAgent.ClaudeCode => ReadClaudeCodeEvent(type, value, outcome),
                        ArenaAgent.Codex => ReadCodexEvent(type, outcome),
                        ArenaAgent.OpenCode => ReadOpenCodeEvent(type, value, outcome),
                        _ => throw new ArgumentOutOfRangeException(nameof(agent)),
                    };
                }
                catch (JsonException)
                {
                    // CLI banners and a truncated first line need not be valid JSON.
                }
            }

            return outcome;
        }

        private static Outcome ReadClaudeCodeEvent(string? type, JsonElement value, Outcome current)
        {
            if (type != "result")
            {
                return current;
            }

            if (ReadString(value, "subtype") != "success"
                || !value.TryGetProperty("is_error", out var isError)
                || isError.ValueKind != JsonValueKind.False)
            {
                return Outcome.Failed;
            }

            return Outcome.Completed;
        }

        private static Outcome ReadCodexEvent(string? type, Outcome current) => type switch
        {
            "turn.failed" or "turn.interrupted" => Outcome.Failed,
            // A top-level error can be followed by a successful retry and turn.completed.
            "error" when current != Outcome.Failed => Outcome.ProviderError,
            "turn.completed" when current != Outcome.Failed => Outcome.Completed,
            _ => current,
        };

        private static Outcome ReadOpenCodeEvent(string? type, JsonElement value, Outcome current)
        {
            if (current is Outcome.Failed or Outcome.PermissionDenied)
            {
                return current;
            }

            return type switch
            {
                "error" => Outcome.Failed,
                "done" when HasItems(value, "rejected") => Outcome.PermissionDenied,
                "done" => ReadString(value, "reason") == "idle" ? Outcome.Completed : Outcome.Failed,
                "step_start" or "tool_use" => Outcome.Incomplete,
                // OpenCode 2 can reconcile final text after session idle without a step_finish event.
                "text" when value.TryGetProperty("part", out var part)
                    && !string.IsNullOrWhiteSpace(ReadString(part, "text")) => Outcome.Completed,
                "step_finish" when value.TryGetProperty("part", out var part) => ReadString(part, "reason") == "stop"
                    ? Outcome.Completed
                    : Outcome.Incomplete,
                _ => current,
            };
        }

        private static string? ReadString(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;

        private static bool HasItems(JsonElement value, string name) =>
            value.TryGetProperty(name, out var items)
            && items.ValueKind == JsonValueKind.Array
            && items.GetArrayLength() > 0;

        private enum Outcome
        {
            Incomplete,
            Completed,
            Failed,
            ProviderError,
            PermissionDenied,
        }
    }
}
