using Xunit;

namespace Ntilde.Arena.Tests
{
    public sealed class CliAgentRunnerTests
    {
        [Theory]
        [InlineData(ArenaAgent.ClaudeCode, "claude", "--output-format stream-json",
            """{"type":"result","subtype":"success","is_error":false}""")]
        [InlineData(ArenaAgent.Codex, "codex", "exec --sandbox workspace-write", """{"type":"turn.completed"}""")]
        [InlineData(ArenaAgent.OpenCode, "opencode", "--standalone run --format json", """{"type":"done","reason":"idle"}""")]
        public async Task InvokesCliWithTaskOnStdinInTheRequestedDirectory(
            ArenaAgent agent, string name, string expectedFlags, string completion)
        {
            if (OperatingSystem.IsWindows()) return;

            var scratch = Directory.CreateTempSubdirectory("arena-test-");
            try
            {
                var token = TestContext.Current.CancellationToken;
                var bin = scratch.CreateSubdirectory("custom tools").FullName;
                var directory = scratch.CreateSubdirectory("working tree").FullName;
                var tool = Path.Combine(bin, name);
                const string task = "Fix $HOME; echo 'no' | cat\nمرحبا";
                await File.WriteAllTextAsync(tool,
                    "#!/bin/sh\nset -eu\nprintf '%s' \"$*\" > args\ncat > task\necho '" + completion + "'\n", token);
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);

                await new CliAgentRunner(bin).RunAsync(agent, directory, task, token);

                Assert.Equal(task, await File.ReadAllTextAsync(Path.Combine(directory, "task"), token));
                var arguments = await File.ReadAllTextAsync(Path.Combine(directory, "args"), token);
                Assert.Contains(expectedFlags, arguments, StringComparison.Ordinal);
                Assert.DoesNotContain("HOME", arguments, StringComparison.Ordinal);
            }
            finally
            {
                scratch.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData(ArenaAgent.ClaudeCode, """{"type":"result","subtype":"success","is_error":false}""")]
        [InlineData(ArenaAgent.ClaudeCode, """{"type":"result","subtype":"success","is_error":false,"permission_denials":[{}]}""")]
        [InlineData(ArenaAgent.Codex, """{"type":"turn.completed","usage":{}}""")]
        [InlineData(ArenaAgent.OpenCode, """{"type":"step_finish","part":{"reason":"stop"}}""")]
        [InlineData(ArenaAgent.OpenCode, """{"type":"text","part":{"text":"Finished"}}""")]
        public void AcceptsStructuredCompletion(ArenaAgent agent, string output)
        {
            CliAgentRunner.VerifyResult(agent, new ProcessResult(0, output, string.Empty, false));
        }

        [Theory]
        [InlineData(ArenaAgent.ClaudeCode, """{"type":"result","subtype":"error_during_execution","is_error":true}""")]
        [InlineData(ArenaAgent.ClaudeCode, """{"type":"result","subtype":"success","is_error":true}""")]
        [InlineData(ArenaAgent.Codex, """{"type":"turn.failed","error":{"message":"failed"}}""")]
        [InlineData(ArenaAgent.Codex, """{"type":"error","message":"failed"}""")]
        [InlineData(ArenaAgent.OpenCode, """{"type":"error","error":{"message":"failed"}}""")]
        [InlineData(ArenaAgent.OpenCode, """{"type":"step_finish","part":{"reason":"tool-calls"}}""")]
        public void RejectsStructuredFailureDespiteExitZero(ArenaAgent agent, string output)
        {
            Assert.Throws<InvalidOperationException>(() =>
                CliAgentRunner.VerifyResult(agent, new ProcessResult(0, output, string.Empty, false)));
        }

        [Theory]
        [InlineData(ArenaAgent.OpenCode, """{"type":"done","reason":"idle","rejected":[{}]}""")]
        public void ReportsStructuredPermissionDenials(ArenaAgent agent, string output)
        {
            var exception = Assert.Throws<InvalidOperationException>(() =>
                CliAgentRunner.VerifyResult(agent, new ProcessResult(0, output, string.Empty, false)));

            Assert.Contains("permissions", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void AcceptsCompletionAfterTransientCodexError()
        {
            const string output = """
                {"type":"error","message":"Reconnecting"}
                {"type":"turn.completed"}
                """;

            CliAgentRunner.VerifyResult(ArenaAgent.Codex, new ProcessResult(0, output, string.Empty, false));
        }

        [Fact]
        public void RejectsMissingCompletionAfterOpenCodeUsesAnotherTool()
        {
            const string output = """
                {"type":"text","part":{"text":"I'll edit a file."}}
                {"type":"tool_use","part":{"state":{"status":"completed"}}}
                """;

            Assert.Throws<InvalidOperationException>(() =>
                CliAgentRunner.VerifyResult(ArenaAgent.OpenCode, new ProcessResult(0, output, string.Empty, false)));
        }

        [Fact]
        public void UsesExitStatusAndOmitsRawProviderOutputFromErrors()
        {
            var result = new ProcessResult(21, """{"type":"turn.completed"}""", "private task text", true);

            var exception = Assert.Throws<InvalidOperationException>(() =>
                CliAgentRunner.VerifyResult(ArenaAgent.Codex, result));

            Assert.Contains("21", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Error, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void FindsCompletionAfterATruncatedEvent()
        {
            const string output = """
                {"partial
                {"type":"turn.completed"}
                """;

            CliAgentRunner.VerifyResult(ArenaAgent.Codex, new ProcessResult(0, output, string.Empty, true));
        }
    }
}
