using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class CodexResumableCompactionTests
{
    private const string HandoffSummary = """
        1. **Core Objective & Constraints**: Complete the release.
        Do not publish.

        2. **Current Progress & Key Decisions**:
        Release tests passed with 2840/2840.

        3. **Critical Context & Exact Data**:
        Command: dotnet test tests/LLMGateway.Tests -c Release --no-build
        Error code: PRI210

        4. **Remaining Tasks & Next Steps**:
        Fix the app build, then run isolated smoke.
        """;

    [Fact]
    public void Four_section_handoff_is_parsed_stored_and_wrapped_for_the_next_turn()
    {
        var responsePayload = JsonSerializer.Serialize(new
        {
            status = "completed",
            output = new[]
            {
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = HandoffSummary } } }
            }
        });
        const string history = """
            {"input":[
              {"type":"message","role":"user","content":"Finish the release. Do not publish."},
              {"type":"function_call","name":"exec_command","call_id":"tests","arguments":"{\"cmd\":\"dotnet test tests/LLMGateway.Tests -c Release --no-build\"}"},
              {"type":"function_call_output","call_id":"tests","output":"Process exited with code 0\nPassed: 2840, Total: 2840"}
            ]}
            """;

        Assert.True(CodexCompactionRelay.TryBuildResume(history, null, responsePayload, false, false, "test", null, out var result));
        Assert.False(result.IsLocal);
        using var response = JsonDocument.Parse(result.Payload.ResponsePayload);
        var encrypted = response.RootElement.GetProperty("output")[0].GetProperty("encrypted_content").GetString();
        Assert.True(CodexResumeCheckpoint.TryDecode(encrypted, out var checkpoint));
        Assert.Equal("Complete the release.\nDo not publish.", checkpoint.HandoffSummary!.CoreObjectiveAndConstraints);
        Assert.Equal("Fix the app build, then run isolated smoke.", checkpoint.HandoffSummary.RemainingTasksAndNextSteps);
        var verifiedGate = Assert.Single(checkpoint.Gates);
        Assert.Equal("passed", verifiedGate.Status);
        Assert.Equal("paired tool result", verifiedGate.Evidence.Source);
        Assert.Contains("2840/2840", verifiedGate.Evidence.Detail, StringComparison.Ordinal);

        var replay = CodexCompactionText.ToReplayText(encrypted);
        Assert.StartsWith(CodexResumeCheckpoint.ReplayPrefix, replay, StringComparison.Ordinal);
        Assert.Contains("<context_summary>", replay, StringComparison.Ordinal);
        Assert.Contains("</context_summary>", replay, StringComparison.Ordinal);
        Assert.Contains("Command: dotnet test tests/LLMGateway.Tests -c Release --no-build", replay, StringComparison.Ordinal);
        Assert.Contains("Error code: PRI210", replay, StringComparison.Ordinal);
        Assert.Contains("Verified gate: release-tests", replay, StringComparison.Ordinal);
        Assert.Contains("(paired tool result)", replay, StringComparison.Ordinal);
        Assert.Contains("2840/2840", replay, StringComparison.Ordinal);
        Assert.Contains(CodexResumeCheckpoint.ReplayInstructions, replay, StringComparison.Ordinal);
        Assert.Equal(1, Count(replay, "<context_summary>"));

        var nextHistory = JsonSerializer.Serialize(new
        {
            input = new[] { new { type = "message", role = "user", content = replay } }
        });
        Assert.True(CodexCompactionRelay.TryBuildResume(nextHistory, encrypted, responsePayload, false, false, "test", null, out var next));
        Assert.False(next.IsLocal);
        using var nextResponse = JsonDocument.Parse(next.Payload.ResponsePayload);
        var nextEnvelope = nextResponse.RootElement.GetProperty("output")[0].GetProperty("encrypted_content").GetString();
        Assert.True(CodexResumeCheckpoint.TryDecode(nextEnvelope, out var nextCheckpoint));
        var inheritedGate = Assert.Single(nextCheckpoint.Gates);
        Assert.Equal("passed", inheritedGate.Status);
        Assert.Equal("prior checkpoint (not independently verified)", inheritedGate.Evidence.Source);
        var nextReplay = CodexCompactionText.ToReplayText(nextEnvelope);
        Assert.Equal(1, Count(nextReplay, "<context_summary>"));
        Assert.Equal(1, Count(nextReplay, "</context_summary>"));
        Assert.Equal(1, Count(nextReplay, "1. **Core Objective & Constraints**:"));
        Assert.Contains("Error code: PRI210", nextReplay, StringComparison.Ordinal);
        Assert.Contains("Verified gate: release-tests", nextReplay, StringComparison.Ordinal);
        Assert.Contains("(prior checkpoint (not independently verified))", nextReplay, StringComparison.Ordinal);
        Assert.Contains("2840/2840", nextReplay, StringComparison.Ordinal);
    }

    [Fact]
    public void Legacy_lgw4_checkpoint_without_handoff_sections_uses_the_new_wrapper()
    {
        const string legacyJson = """{"goal":"Finish the release","phase":"Testing","nextStep":"Run isolated smoke","constraints":["Do not publish"],"decisions":["Keep the current route"],"gates":[],"context":["PRI210 blocked the app build"]}""";
        var envelope = CodexResumeCheckpoint.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(legacyJson));

        var replay = CodexCompactionText.ToReplayText(envelope);

        Assert.Contains("<context_summary>", replay, StringComparison.Ordinal);
        Assert.Contains("1. **Core Objective & Constraints**:", replay, StringComparison.Ordinal);
        Assert.Contains("Do not publish", replay, StringComparison.Ordinal);
        Assert.Contains("2. **Current Progress & Key Decisions**:", replay, StringComparison.Ordinal);
        Assert.Contains("3. **Critical Context & Exact Data**:", replay, StringComparison.Ordinal);
        Assert.Contains("PRI210", replay, StringComparison.Ordinal);
        Assert.Contains("4. **Remaining Tasks & Next Steps**:", replay, StringComparison.Ordinal);
        Assert.Contains("Run isolated smoke", replay, StringComparison.Ordinal);
    }

    [Fact]
    public void Handoff_parser_requires_all_four_sections_in_order()
    {
        Assert.True(CodexResumeCheckpoint.TryParseHandoffSummary(HandoffSummary, out _));
        Assert.False(CodexResumeCheckpoint.TryParseHandoffSummary("""
            1. **Core Objective & Constraints**:
            Goal
            3. **Critical Context & Exact Data**:
            Missing progress section
            4. **Remaining Tasks & Next Steps**:
            Next
            """, out _));
        Assert.False(CodexResumeCheckpoint.TryParseHandoffSummary("Preface\n" + HandoffSummary, out _));
    }

    [Fact]
    public void Incomplete_four_section_summary_uses_the_local_history_fallback()
    {
        var incomplete = HandoffSummary.Replace(
            "2. **Current Progress & Key Decisions**:", "3. **Critical Context & Exact Data**:", StringComparison.Ordinal);
        var responsePayload = JsonSerializer.Serialize(new
        {
            status = "completed",
            output = new[]
            {
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = incomplete } } }
            }
        });
        const string history = """{"input":[{"type":"message","role":"user","content":"Continue the release build. Do not publish."}]}""";

        Assert.True(CodexCompactionRelay.TryBuildResume(history, null, responsePayload, false, false, "test", null, out var result));
        Assert.True(result.IsLocal);
        using var response = JsonDocument.Parse(result.Payload.ResponsePayload);
        var encrypted = response.RootElement.GetProperty("output")[0].GetProperty("encrypted_content").GetString();
        var replay = CodexCompactionText.ToReplayText(encrypted);
        Assert.Contains("Continue the release build. Do not publish.", replay, StringComparison.Ordinal);
        Assert.DoesNotContain("Fix the app build", replay, StringComparison.Ordinal);
    }

    private static int Count(string value, string token) =>
        (value.Length - value.Replace(token, "", StringComparison.Ordinal).Length) / token.Length;

    [Fact]
    public void Paired_build_rerun_updates_only_its_own_gate_and_plans_remain_unconfirmed()
    {
        const string history = """
            [
              {"type":"message","role":"user","content":"Finish the release build. Do not publish."},
              {"type":"function_call","name":"exec_command","call_id":"test","arguments":"{\"cmd\":\"dotnet test tests/LLMGateway.Tests -c Release --no-build\"}"},
              {"type":"function_call_output","call_id":"test","output":"Process exited with code 0\nPassed: 2840, Total: 2840"},
              {"type":"function_call","name":"exec_command","call_id":"app1","arguments":"{\"cmd\":\"dotnet build src/LLMGateway.App/LLMGateway.App.csproj -c Release\"}"},
              {"type":"function_call_output","call_id":"app1","output":"Process exited with code 1\nPRI210"},
              {"type":"function_call","name":"exec_command","call_id":"app2","arguments":"{\"cmd\":\"dotnet build src/LLMGateway.App/LLMGateway.App.csproj -c Release\"}"},
              {"type":"function_call_output","call_id":"app2","output":"Chunk ID: 1234\nWall time: 2.1 seconds\nProcess exited with code 0\nLLMGateway.pri"},
              {"type":"message","role":"assistant","content":"Next I will check the solution build and isolated smoke."},
              {"type":"function_call_output","call_id":"no-matching-call","output":"Process exited with code 0\nSolution build passed"}
            ]
            """;
        using var input = JsonDocument.Parse(history);
        var checkpoint = CodexCompactionEvidence.Extract(input.RootElement, [], null);
        var gates = checkpoint.Gates.ToDictionary(static gate => gate.Key);
        Assert.Equal("passed", gates["release-tests"].Status);
        Assert.Contains("2840/2840", gates["release-tests"].Evidence.Detail, StringComparison.Ordinal);
        Assert.Equal("passed", gates["app-release-build"].Status);
        Assert.Equal("paired tool result", gates["app-release-build"].Evidence.Source);
        Assert.Contains("LLMGateway.pri", gates["app-release-build"].Evidence.Reference, StringComparison.Ordinal);
        Assert.Equal("unknown", gates["solution-release-build"].Status);
        Assert.Equal("unknown", gates["isolated-smoke"].Status);
        Assert.Contains("isolated smoke", checkpoint.NextStep, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_budgets_hold_for_large_unicode_and_json_escaped_facts()
    {
        var value = string.Concat(Enumerable.Repeat("文\"<&𐐀", 10000));
        var checkpoint = new ResumeCheckpoint(value, value, value, [value], [value], [], [value]);
        Assert.True(CodexResumeCheckpoint.TryCurateAndEncode(checkpoint, true, out var envelope, out var tier, out var replayBytes));
        Assert.Equal(ResumeCheckpointTier.Minimal, tier);
        Assert.InRange(replayBytes, 1, CodexResumeCheckpoint.MinimalBytes);
        Assert.InRange(Convert.FromBase64String(envelope[CodexResumeCheckpoint.Prefix.Length..]).Length, 1, CodexResumeCheckpoint.MinimalBytes);
        Assert.True(CodexResumeCheckpoint.TryDecode(envelope, out _));
    }

    [Fact]
    public void Oversized_handoff_sections_omit_only_complete_lines_and_keep_the_size_budget()
    {
        var line = "Exact path C:\\workspace\\" + new string('x', 10000);
        var checkpoint = new ResumeCheckpoint("Goal", "Phase", "Next", [], [], [], [],
            new ResumeHandoffSummary(line, line, line, line));

        Assert.True(CodexResumeCheckpoint.TryCurateAndEncode(checkpoint, minimalOnly: true,
            out var envelope, out _, out var replayBytes));
        Assert.InRange(replayBytes, 1, CodexResumeCheckpoint.MinimalBytes);
        Assert.True(CodexResumeCheckpoint.TryDecode(envelope, out var decoded));
        Assert.All(new[]
        {
            decoded.HandoffSummary!.CoreObjectiveAndConstraints,
            decoded.HandoffSummary.CurrentProgressAndKeyDecisions,
            decoded.HandoffSummary.CriticalContextAndExactData,
            decoded.HandoffSummary.RemainingTasksAndNextSteps,
        }, static section => Assert.Contains("[Omitted lower-priority lines", section, StringComparison.Ordinal));
    }

    [Fact]
    public void Invalid_summary_falls_back_without_carrying_an_old_transcript_forward()
    {
        const string broken = """
            {"status":"completed","output":[{"type":"message","content":[{"text":"{bad summary"}]}]}
            """;
        string? prior = null;
        var lengths = new List<int>();
        for (var i = 0; i < 6; i++)
        {
            var history = JsonSerializer.Serialize(new
            {
                input = new[]
                {
                    new { type = "message", role = "user", content = "Finish the release build. Do not publish." },
                    new { type = "message", role = "assistant", content = "Release tests passed: 2840/2840. App Release build passed; PRI exists. Isolated smoke is not confirmed." }
                }
            });
            Assert.True(CodexCompactionRelay.TryBuildResume(history, prior, broken, false, false, "test", null, out var result));
            Assert.True(result.IsLocal);
            using var response = JsonDocument.Parse(result.Payload.ResponsePayload);
            var item = Assert.Single(response.RootElement.GetProperty("output").EnumerateArray());
            Assert.Equal("compaction", item.GetProperty("type").GetString());
            prior = Assert.IsType<string>(item.GetProperty("encrypted_content").GetString());
            Assert.StartsWith("lgw4:", prior, StringComparison.Ordinal);
            var replay = CodexCompactionText.ToReplayText(prior);
            Assert.Contains("Do not publish", replay, StringComparison.Ordinal);
            Assert.Contains("2840/2840", replay, StringComparison.Ordinal);
            Assert.DoesNotContain("{bad summary", replay, StringComparison.Ordinal);
            lengths.Add(Encoding.UTF8.GetByteCount(replay));
        }
        Assert.All(lengths, length => Assert.InRange(length, 1, 8 * 1024));
        Assert.InRange(lengths[^1], 1, lengths[0] + 512);
    }

    [Theory]
    [InlineData(429, "rate_limit_exceeded")]
    [InlineData(503, "oauth_account_changed")]
    [InlineData(502, "upstream_response_too_large")]
    [InlineData(503, "insufficient_quota")]
    public void Protected_upstream_failures_do_not_become_local_success(int status, string code)
    {
        var error = JsonSerializer.Serialize(new { error = new { code } });
        Assert.False(CodexCompactionRelay.IsRecoverableSummaryFailure(status, error));
    }
}
