using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class CodexNativeContextPreservationTests
{
    [Fact]
    public void Full_history_preserves_native_prefix_and_appended_tool_loading_while_snapshot_remains_portable()
    {
        var store = new ResponsesConversationReplayStore();
        const string first = """
            {"model":"gpt","instructions":"stable rules","prompt_cache_key":"thread-1","input":[
              {"type":"message","role":"user","content":"question"},
              {"type":"reasoning","id":"r1","encrypted_content":"native-only"},
              {"type":"message","role":"assistant","content":"answer"},
              {"type":"additional_tools","tools":[{"type":"custom","name":"exec"}]},
              {"type":"message","role":"user","content":"follow-up"}]}
            """;
        var firstPrepared = Prepare(store, first);
        Assert.Equal(first, firstPrepared.UpstreamRequestJson);
        Assert.DoesNotContain("native-only", firstPrepared.PortableRequestJson);
        Assert.DoesNotContain("additional_tools", firstPrepared.PortableRequestJson);
        Assert.DoesNotContain("stable rules", firstPrepared.PortableRequestJson);

        // A later complete-history HTTP turn must retain all preceding input
        // items in their original positions, including dynamic tool definitions.
        var second = JsonNode.Parse(first)!.AsObject();
        second["input"]!.AsArray().Add(new JsonObject
        {
            ["type"] = "message", ["role"] = "assistant", ["content"] = "another answer"
        });
        second["input"]!.AsArray().Add(new JsonObject
        {
            ["type"] = "additional_tools", ["tools"] = new JsonArray
            {
                new JsonObject { ["type"] = "custom", ["name"] = "new_tool" }
            }
        });
        var secondPrepared = Prepare(store, second.ToJsonString());
        using var original = JsonDocument.Parse(firstPrepared.UpstreamRequestJson);
        using var expanded = JsonDocument.Parse(secondPrepared.UpstreamRequestJson);
        var prefix = original.RootElement.GetProperty("input");
        var nextInput = expanded.RootElement.GetProperty("input");
        for (var index = 0; index < prefix.GetArrayLength(); index++)
        {
            Assert.Equal(prefix[index].GetRawText(), nextInput[index].GetRawText());
        }
        Assert.Equal("additional_tools", nextInput[6].GetProperty("type").GetString());
    }

    [Fact]
    public void First_turn_and_same_route_continuation_keep_instructions_at_top_level()
    {
        var store = new ResponsesConversationReplayStore();
        const string first = """{"model":"gpt","instructions":"stable rules","input":"hello"}""";
        var prepared = Prepare(store, first);
        Assert.Equal(first, prepared.UpstreamRequestJson);
        Assert.True(store.TryStorePortableCompleted(prepared.PortableRequestJson, Response("resp_1"), false, "codex/gpt", "partition"));
        const string next = """{"model":"gpt","instructions":"stable rules","previous_response_id":"resp_1","input":"again"}""";
        Assert.Equal(next, Prepare(store, next).UpstreamRequestJson);

        var foreign = store.PreparePortableRequest(next, "vendor/model", "partition", false, true);
        Assert.DoesNotContain("previous_response_id", foreign.UpstreamRequestJson);
        Assert.Contains("hello", foreign.UpstreamRequestJson);
        Assert.Contains("answer", foreign.UpstreamRequestJson);
        Assert.Contains("again", foreign.UpstreamRequestJson);
    }

    [Theory]
    [InlineData("function_call", "function_call_output", "arguments")]
    [InlineData("custom_tool_call", "custom_tool_call_output", "input")]
    public void Self_contained_tool_round_after_restart_preserves_exact_native_items(string callType, string outputType, string argumentName)
    {
        var request = $$"""{"model":"gpt","input":[{"type":"reasoning","id":"r1","encrypted_content":"state"},{"type":"{{callType}}","id":"native-id","call_id":"call1","name":"lookup","{{argumentName}}":"{}"},{"type":"{{outputType}}","call_id":"call1","output":"done"}]}""";
        var prepared = Prepare(new ResponsesConversationReplayStore(), request);
        Assert.Equal(request, prepared.UpstreamRequestJson);
        Assert.DoesNotContain("encrypted_content", prepared.PortableRequestJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Native_preservation_does_not_bypass_known_foreign_tool_ownership(bool withPreviousResponse)
    {
        var store = new ResponsesConversationReplayStore();
        Assert.True(store.TryStorePortableCompleted("""{"input":"lookup"}""", ToolResponse("resp_other", "foreign"), false, "other/route", "partition", true));
        var request = AddPreviousResponse(store, ToolRequest("foreign"), withPreviousResponse);
        var error = Assert.Throws<ProtocolAdapterException>(() => Prepare(store, request));
        Assert.Equal("native_tool_context_unavailable", error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Native_preservation_replaces_a_conflicting_client_copy_with_verified_sidecar(bool withPreviousResponse)
    {
        var store = new ResponsesConversationReplayStore();
        Assert.True(store.TryStorePortableCompleted("""{"input":"lookup"}""", ToolResponse("resp_same", "trusted"), false, "codex/gpt", "partition", true));
        var request = AddPreviousResponse(store, ToolRequest("different-client-copy"), withPreviousResponse);
        var prepared = Prepare(store, request);
        Assert.Contains("trusted", prepared.UpstreamRequestJson);
        Assert.DoesNotContain("different-client-copy", prepared.UpstreamRequestJson);
    }

    [Fact]
    public void Native_preservation_still_rejects_incomplete_tool_round_after_restart()
    {
        const string request = """{"model":"gpt","input":[{"type":"reasoning","encrypted_content":"state"},{"type":"custom_tool_call","call_id":"call1","name":"exec","input":"{}"},{"type":"function_call_output","call_id":"call1","output":"done"}]}""";
        var error = Assert.Throws<ProtocolAdapterException>(() => Prepare(new ResponsesConversationReplayStore(), request));
        Assert.Equal("native_tool_context_unavailable", error.Code);
    }

    [Fact]
    public void Native_compaction_is_retained_for_first_party_but_cannot_leak_to_a_foreign_route()
    {
        var store = new ResponsesConversationReplayStore();
        const string request = """{"model":"gpt","input":[{"type":"compaction","encrypted_content":"opaque-native"},{"type":"message","role":"user","content":"continue"}]}""";
        var prepared = Prepare(store, request);
        Assert.Equal(request, prepared.UpstreamRequestJson);
        Assert.True(store.TryStorePortableCompleted(prepared.PortableRequestJson, Response("resp_compacted"), false, "codex/gpt", "partition"));
        const string next = """{"model":"gpt","previous_response_id":"resp_compacted","input":"next"}""";
        Assert.Equal(next, Prepare(store, next).UpstreamRequestJson);
        var error = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(next, "vendor/model", "partition", false, true));
        Assert.Equal("opaque_compaction_not_portable", error.Code);
    }

    [Fact]
    public void Unknown_response_or_wrong_partition_remains_fail_closed()
    {
        var store = new ResponsesConversationReplayStore();
        Assert.True(store.TryStorePortableCompleted("""{"input":"hello"}""", Response("resp_private"), false, "codex/gpt", "other-partition"));
        var error = Assert.Throws<ProtocolAdapterException>(() => Prepare(store, """{"previous_response_id":"resp_private","input":"continue"}"""));
        Assert.Equal("previous_response_unavailable", error.Code);
    }

    private static PreparedResponsesContext Prepare(ResponsesConversationReplayStore store, string request)
        => store.PreparePortableRequest(request, "codex/gpt", "partition", true, true);

    private static string AddPreviousResponse(ResponsesConversationReplayStore store, string request, bool addPreviousResponse)
    {
        if (!addPreviousResponse) return request;
        Assert.True(store.TryStorePortableCompleted("""{"input":"hello"}""", Response("resp_previous"), false, "codex/gpt", "partition"));
        var json = JsonNode.Parse(request)!.AsObject();
        json["previous_response_id"] = "resp_previous";
        return json.ToJsonString();
    }

    private static string Response(string id)
        => $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]}""";

    private static string ToolResponse(string id, string state)
        => $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"{{state}}"},{"type":"function_call","id":"fc1","call_id":"call1","name":"lookup","arguments":"{}"}]}""";

    private static string ToolRequest(string state)
        => $$"""{"model":"gpt","input":[{"type":"reasoning","id":"r1","encrypted_content":"{{state}}"},{"type":"function_call","id":"fc1","call_id":"call1","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call1","output":"done"}]}""";
}
