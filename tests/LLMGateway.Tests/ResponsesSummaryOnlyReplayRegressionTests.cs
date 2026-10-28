using System.Text.Json.Nodes;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesSummaryOnlyReplayRegressionTests
{
    [Theory]
    [InlineData(false, "absent")]
    [InlineData(false, "null")]
    [InlineData(false, "empty")]
    [InlineData(true, "absent")]
    [InlineData(true, "null")]
    [InlineData(true, "empty")]
    public void Summary_only_tool_history_can_return_from_third_party_to_first_party(bool nativeFullInput, string encoding)
    {
        var store = new ResponsesConversationReplayStore();
        var input = CreateHistory(127, encoding);
        var request = new JsonObject { ["model"] = "m", ["prompt_cache_key"] = "stable-prefix", ["input"] = input };
        var vendor = store.PreparePortableRequest(request.ToJsonString(), "vendor/flash", "partition", false);
        Assert.True(store.TryStorePortableCompleted(vendor, Answer("vendor"), false, "vendor/flash", "partition"));

        var prepared = store.PreparePortableRequest(request.ToJsonString(), "codex/luna", "partition",
            includeNativeToolReasoning: true, preserveNativeIfSameRoute: nativeFullInput, allowNativeOnlyItems: nativeFullInput);
        var upstream = JsonNode.Parse(prepared.UpstreamRequestJson)!;
        var actual = upstream["input"]!.AsArray();
        Assert.Equal(127, actual.Count(item => item?["type"]?.ToString() == "function_call"));
        Assert.Equal(127, actual.Count(item => item?["type"]?.ToString() == "function_call_output"));
        Assert.Equal(input.Where(item => item?["type"]?.ToString() != "reasoning").Select(item => item!.ToJsonString()),
            actual.Select(item => item!.ToJsonString()));
        Assert.Equal("stable-prefix", upstream["prompt_cache_key"]!.ToString());
        Assert.DoesNotContain("summary_text", prepared.PortableRequestJson);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("null")]
    [InlineData("empty")]
    public void Summary_only_reasoning_does_not_require_native_tool_provenance(string encoding)
    {
        var input = new JsonArray(Reasoning(encoding), JsonNode.Parse(
            """{"type":"shell_call","call_id":"native-call","action":{"commands":["echo fixture"]}}"""));
        var prepared = new ResponsesConversationReplayStore().PreparePortableRequest(
            new JsonObject { ["model"] = "m", ["input"] = input }.ToJsonString(), "codex/luna", "partition", true, true, true);
        Assert.DoesNotContain("summary_text", prepared.UpstreamRequestJson);
        Assert.Contains("shell_call", prepared.UpstreamRequestJson);
        Assert.False(prepared.IsPortable);
    }

    [Fact]
    public void Dropping_summary_only_history_preserves_verified_opaque_reasoning_on_its_source_route()
    {
        var store = new ResponsesConversationReplayStore();
        Assert.True(store.TryStorePortableCompleted("""{"model":"m","input":"start"}""",
            """{"id":"native","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"source-state"},{"type":"function_call","call_id":"native-call","name":"lookup","arguments":"{}"}]}""",
            false, "codex/luna", "partition", true));
        var input = CreateHistory(1, "null");
        input.Add(JsonNode.Parse("""{"type":"reasoning","id":"r1","encrypted_content":"source-state"}"""));
        input.Add(JsonNode.Parse("""{"type":"function_call","call_id":"native-call","name":"lookup","arguments":"{}"}"""));
        input.Add(JsonNode.Parse("""{"type":"function_call_output","call_id":"native-call","output":"ok"}"""));
        var request = new JsonObject { ["model"] = "m", ["input"] = input }.ToJsonString();
        var prepared = store.PreparePortableRequest(request, "codex/luna", "partition", true, true, true);
        Assert.Contains("source-state", prepared.UpstreamRequestJson);
        Assert.DoesNotContain("summary_text", prepared.UpstreamRequestJson);
        Assert.DoesNotContain("source-state", prepared.PortableRequestJson);
        Assert.DoesNotContain("source-state", store.PreparePortableRequest(request, "vendor/flash", "partition", false).UpstreamRequestJson);
    }

    [Theory]
    [InlineData("\"source-state\"")]
    [InlineData("123")]
    [InlineData("{}")]
    public void Opaque_or_malformed_native_reasoning_still_requires_provenance(string state)
    {
        var request = $$$"""{"model":"m","input":[{"type":"reasoning","encrypted_content":{{{state}}}},{"type":"shell_call","call_id":"native-call","action":{"commands":["echo fixture"]}}]}""";
        Assert.Equal("native_tool_context_unavailable", Assert.Throws<ProtocolAdapterException>(() =>
            new ResponsesConversationReplayStore().PreparePortableRequest(request, "codex/luna", "partition", true, true, true)).Code);
    }

    internal static JsonArray CreateHistory(int count, string encoding = "null")
    {
        var input = new JsonArray();
        for (var index = 0; index < count; index++)
        {
            input.Add(Reasoning(encoding));
            input.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = $"call-{index}", ["name"] = "lookup", ["arguments"] = "{}" });
            input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = $"call-{index}", ["output"] = $"result-{index}" });
        }
        return input;
    }

    private static JsonObject Reasoning(string encoding)
    {
        var item = new JsonObject { ["type"] = "reasoning", ["summary"] = new JsonArray(
            new JsonObject { ["type"] = "summary_text", ["text"] = "vendor summary" }) };
        if (encoding != "absent") item["encrypted_content"] = encoding == "null" ? null : JsonValue.Create("");
        return item;
    }

    private static string Answer(string id) => $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""";
}
