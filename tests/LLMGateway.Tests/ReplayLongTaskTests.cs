using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ReplayLongTaskTests
{
    [Fact]
    public void Gateway_compaction_checkpoint_is_expanded_even_on_its_source_route()
    {
        var store = CreateStore(maxChainLength: 8);
        var envelope = CodexCompactionText.Encode("Keep the active migration decision and unfinished verification.");
        var response = $$"""{"id":"resp_compact_gateway_checkpoint","object":"response","status":"completed","output":[{"type":"compaction","id":"cmp_gateway","encrypted_content":"{{envelope}}"}]}""";

        var initialContext = store.PreparePortableRequest(
            """{"model":"codex-model","input":"the older transcript"}""",
            "codex/model",
            "auth-partition",
            includeNativeToolReasoning: false);
        Assert.True(store.TryStorePortableCompleted(
            initialContext,
            response,
            streaming: false,
            "codex/model",
            conversationPartition: "auth-partition",
            isSyntheticCheckpoint: true));

        var prepared = store.PreparePortableRequest(
            """{"model":"codex-model","previous_response_id":"resp_compact_gateway_checkpoint","input":"continue the task"}""",
            "codex/model",
            "auth-partition",
            includeNativeToolReasoning: false,
            preserveNativeIfSameRoute: true);

        Assert.DoesNotContain("previous_response_id", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("Keep the active migration decision and unfinished verification.", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("encrypted_content", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_lgw3_checkpoint_is_stored_and_replayed_after_compaction()
    {
        var store = CreateStore(maxChainLength: 8);
        var exact = new string('x', 4097);
        var empty = new CodexCompactionText.PortableCheckpoint(2, [], [], [], [], [], []);
        Assert.True(CodexCompactionText.TryMergeAndEncode(empty, [], [exact], out var envelope, out var error));
        Assert.Empty(error);
        var response = JsonSerializer.Serialize(new
        {
            id = "resp_compact_long_checkpoint",
            @object = "response",
            status = "completed",
            output = new[]
            {
                new { type = "compaction", id = "cmp_long", encrypted_content = envelope }
            }
        });

        var initialContext = store.PreparePortableRequest(
            """{"model":"codex-model","input":"older transcript"}""",
            "codex/model",
            "auth-partition",
            includeNativeToolReasoning: false);
        Assert.True(store.TryStorePortableCompleted(
            initialContext,
            response,
            streaming: false,
            "codex/model",
            conversationPartition: "auth-partition",
            isSyntheticCheckpoint: true));

        var prepared = store.PreparePortableRequest(
            """{"model":"codex-model","previous_response_id":"resp_compact_long_checkpoint","input":"continue"}""",
            "codex/model",
            "auth-partition",
            includeNativeToolReasoning: false,
            preserveNativeIfSameRoute: true);

        Assert.Contains(exact, prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("previous_response_id", prepared.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Active_history_refreshes_ancestor_ttl_across_model_switches()
    {
        var now = DateTimeOffset.Parse("2026-10-30T00:00:00Z");
        var store = new ResponsesConversationReplayStore(16, 1024 * 1024, 256 * 1024, 8,
            TimeSpan.FromHours(2), () => now);

        var first = store.PreparePortableRequest("""{"model":"m","input":"critical decision"}""",
            "codex/model", "auth", includeNativeToolReasoning: false);
        Assert.True(store.TryStorePortableCompleted(first, Response("resp_ttl_1", "recorded decision"), false,
            "codex/model", "auth"));

        now = now.AddMinutes(110);
        var second = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_ttl_1","input":"continue on vendor"}""",
            "vendor/model", "auth", includeNativeToolReasoning: false);
        Assert.Contains("critical decision", second.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.True(store.TryStorePortableCompleted(second, Response("resp_ttl_2", "vendor progress"), false,
            "vendor/model", "auth"));

        now = now.AddMinutes(119);
        var third = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_ttl_2","input":"return to codex"}""",
            "codex/model", "auth", includeNativeToolReasoning: false);
        Assert.Contains("critical decision", third.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("recorded decision", third.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("vendor progress", third.UpstreamRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void A_B_A_history_fold_keeps_semantics_and_source_route_reasoning_separate()
    {
        var store = CreateStore(maxChainLength: 3);
        var first = store.PreparePortableRequest("""{"model":"m","input":"turn one"}""",
            "codex/model-a", "auth", includeNativeToolReasoning: true);
        const string firstResponse = """{"id":"resp_aba_1","object":"response","status":"completed","output":[{"type":"reasoning","id":"reason-a","encrypted_content":"opaque-A-only"},{"type":"function_call","id":"call-item-a","call_id":"call-a","name":"tool-a","arguments":"{}"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer one"}]}]}""";
        Assert.True(store.TryStorePortableCompleted(first, firstResponse, false, "codex/model-a", "auth",
            captureNativeToolReasoning: true));

        PreparedResponsesContext current = first;
        for (var turn = 2; turn <= 4; turn++)
        {
            var route = turn % 2 == 0 ? "vendor/model-b" : "codex/model-a";
            current = store.PreparePortableRequest(
                $$"""{"model":"m","previous_response_id":"resp_aba_{{turn - 1}}","input":"turn {{turn}}"}""",
                route, "auth", includeNativeToolReasoning: false);
            Assert.DoesNotContain("opaque-A-only", current.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.True(store.TryStorePortableCompleted(current, Response($"resp_aba_{turn}", $"answer {Words[turn]}"),
                false, route, "auth", captureNativeToolReasoning: true));
        }

        var returnedToA = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_aba_4","input":[{"type":"function_call_output","call_id":"call-a","output":"done"}]}""",
            "codex/model-a", "auth", includeNativeToolReasoning: true);
        Assert.DoesNotContain("previous_response_id", returnedToA.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("opaque-A-only", returnedToA.UpstreamRequestJson, StringComparison.Ordinal);
        foreach (var marker in new[] { "turn one", "answer one", "turn 2", "answer two", "turn 3", "answer three", "turn 4", "answer four" })
        {
            Assert.Contains(marker, returnedToA.UpstreamRequestJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Hard_entry_limit_evicts_a_whole_cold_session_and_preserves_the_new_chain()
    {
        var now = DateTimeOffset.Parse("2026-10-30T00:00:00Z");
        var store = new ResponsesConversationReplayStore(3, 1024 * 1024, 256 * 1024, 8,
            TimeSpan.FromHours(2), () => now);

        Assert.True(store.TryStoreCompleted("""{"model":"m","input":"session A root"}""",
            Response("resp_session_a1", "A root answer"), false, "vendor/model", "auth"));
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","previous_response_id":"resp_session_a1","input":"session A next"}""",
            Response("resp_session_a2", "A second answer"), false, "vendor/model", "auth"));

        now = now.AddMinutes(1);
        Assert.True(store.TryStoreCompleted("""{"model":"m","input":"session B root"}""",
            Response("resp_session_b1", "B root answer"), false, "vendor/model", "auth"));
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","previous_response_id":"resp_session_b1","input":"session B next"}""",
            Response("resp_session_b2", "B second answer"), false, "vendor/model", "auth"));

        var continuedB = store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_session_b2","input":"continue B"}""",
            "other/model", statelessUpstream: true, conversationPartition: "auth");
        Assert.Contains("session B root", continuedB, StringComparison.Ordinal);
        Assert.Contains("B root answer", continuedB, StringComparison.Ordinal);
        Assert.Contains("B second answer", continuedB, StringComparison.Ordinal);

        var unavailableA = Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_session_a2","input":"continue A"}""",
            "other/model", statelessUpstream: true, conversationPartition: "auth"));
        Assert.Equal("previous_response_unavailable", unavailableA.Code);
    }

    [Fact]
    public void Snapshot_is_rejected_when_hard_limit_cannot_hold_its_full_ancestor_chain()
    {
        var store = new ResponsesConversationReplayStore(1, 1024 * 1024, 256 * 1024, 8,
            TimeSpan.FromHours(1), () => DateTimeOffset.UtcNow);
        Assert.True(store.TryStoreCompleted("""{"model":"m","input":"root stays available"}""",
            Response("resp_hard_limit_1", "root answer"), false, "vendor/model", "auth"));

        Assert.False(store.TryStoreCompleted(
            """{"model":"m","previous_response_id":"resp_hard_limit_1","input":"second turn"}""",
            Response("resp_hard_limit_2", "second answer"), false, "vendor/model", "auth"));
        var root = store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_hard_limit_1","input":"retry"}""",
            "other/model", statelessUpstream: true, conversationPartition: "auth");
        Assert.Contains("root stays available", root, StringComparison.Ordinal);
        Assert.DoesNotContain("second answer", root, StringComparison.Ordinal);
    }

    private static readonly string[] Words = ["", "one", "two", "three", "four"];

    private static ResponsesConversationReplayStore CreateStore(int maxChainLength)
        => new(16, 1024 * 1024, 256 * 1024, maxChainLength, TimeSpan.FromHours(2), () => DateTimeOffset.UtcNow);

    private static string Response(string id, string answer)
        => JsonSerializer.Serialize(new
        {
            id,
            @object = "response",
            status = "completed",
            output = new[]
            {
                new
                {
                    type = "message",
                    role = "assistant",
                    content = new[] { new { type = "output_text", text = answer } }
                }
            }
        });
}
