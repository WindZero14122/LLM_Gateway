using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class CodexResumableCompactionTests
{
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
