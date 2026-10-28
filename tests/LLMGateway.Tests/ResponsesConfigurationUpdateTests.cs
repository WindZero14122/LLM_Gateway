using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesConfigurationUpdateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Configuration_updates_survive_portable_snapshots_and_project_only_on_cross_route(bool streaming)
    {
        var store = new ResponsesConversationReplayStore();
        const string firstRoute = "codex/model";
        const string otherRoute = "vendor/model";
        const string partition = "Bearer local-key";
        var initial = """{"model":"m","reasoning":{"effort":"xhigh","summary":"detailed"},"input":[{"role":"user","content":"start"},{"type":"configuration_update","reasoning":{"effort":"low"}},{"role":"user","content":"continue"}]}""";

        var prepared = store.PreparePortableRequest(initial, firstRoute, partition,
            includeNativeToolReasoning: true, preserveNativeIfSameRoute: true, allowNativeOnlyItems: true);
        Assert.Equal(initial, prepared.UpstreamRequestJson);
        Assert.Contains("configuration_update", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.True(store.TryStorePortableCompleted(prepared, Response("resp_update_1", streaming), streaming,
            firstRoute, partition, captureNativeToolReasoning: true));

        var crossRoute = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_update_1","reasoning":{"effort":"high","summary":"concise"},"input":"next"}""",
            otherRoute, partition, includeNativeToolReasoning: false, preserveNativeIfSameRoute: true);
        using (var request = JsonDocument.Parse(crossRoute.UpstreamRequestJson))
        {
            Assert.Equal("low", request.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.Equal("concise", request.RootElement.GetProperty("reasoning").GetProperty("summary").GetString());
            Assert.DoesNotContain("configuration_update", crossRoute.UpstreamRequestJson, StringComparison.Ordinal);
        }
        Assert.Contains("configuration_update", crossRoute.PortableRequestJson, StringComparison.Ordinal);
        Assert.True(store.TryStorePortableCompleted(crossRoute, Response("resp_update_2", streaming), streaming,
            otherRoute, partition));

        var returned = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_update_2","input":"back"}""",
            firstRoute, partition, includeNativeToolReasoning: true, preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);
        Assert.Contains("configuration_update", returned.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("configuration_update", returned.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_update_at_input_300_is_preserved_for_native_replay()
    {
        var input = new JsonArray();
        for (var index = 0; index < 300; index++)
        {
            input.Add(new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = "turn" + index });
        }
        input.Add(new JsonObject
        {
            ["type"] = "configuration_update",
            ["reasoning"] = new JsonObject { ["effort"] = "low" }
        });
        var request = new JsonObject { ["model"] = "m", ["input"] = input }.ToJsonString();
        var prepared = new ResponsesConversationReplayStore().PreparePortableRequest(
            request, "codex/model", "key", includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true, allowNativeOnlyItems: true);

        Assert.Equal(request, prepared.UpstreamRequestJson);
        Assert.Contains("configuration_update", prepared.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Same_route_delta_reuses_historical_effort_while_current_update_wins()
    {
        var store = new ResponsesConversationReplayStore();
        const string route = "vendor/responses";
        const string partition = "key";
        var initial = store.PreparePortableRequest(
            """{"model":"m","reasoning":{"effort":"xhigh","summary":"detailed"},"input":[{"type":"configuration_update","reasoning":{"effort":"low"}},{"role":"user","content":"first"}]}""",
            route, partition, includeNativeToolReasoning: false, preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: false);
        using (var initialRequest = JsonDocument.Parse(initial.UpstreamRequestJson))
        {
            Assert.Equal("low", initialRequest.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        }
        Assert.True(store.TryStorePortableCompleted(initial, Response("resp_same_route", streaming: false), false, route, partition));

        var continuation = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_same_route","reasoning":{"effort":"high","summary":"concise"},"input":"next"}""",
            route, partition, includeNativeToolReasoning: false, preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: false);
        using (var prepared = JsonDocument.Parse(continuation.UpstreamRequestJson))
        {
            Assert.Equal("resp_same_route", prepared.RootElement.GetProperty("previous_response_id").GetString());
            Assert.Equal("low", prepared.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.Equal("concise", prepared.RootElement.GetProperty("reasoning").GetProperty("summary").GetString());
        }

        var updatedContinuation = store.PreparePortableRequest(
            """{"model":"m","previous_response_id":"resp_same_route","input":[{"type":"configuration_update","reasoning":{"effort":"minimal"}},{"role":"user","content":"change effort"}]}""",
            route, partition, includeNativeToolReasoning: false, preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: false);
        Assert.Equal("minimal", JsonDocument.Parse(updatedContinuation.UpstreamRequestJson).RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Contains("configuration_update", updatedContinuation.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Malformed_configuration_update_is_rejected_at_original_index()
    {
        var input = new JsonArray();
        for (var index = 0; index < 300; index++)
        {
            input.Add(new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = "turn" + index });
        }
        input.Add(new JsonObject
        {
            ["type"] = "configuration_update",
            ["reasoning"] = new JsonObject { ["effort"] = "low" },
            ["opaque"] = "preserve-me"
        });
        var exception = Assert.Throws<ProtocolAdapterException>(() => new ResponsesConversationReplayStore().PreparePortableRequest(
            new JsonObject { ["model"] = "m", ["input"] = input }.ToJsonString(),
            "codex/model", "key", includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true, allowNativeOnlyItems: true));

        Assert.Equal("input[300]", exception.Parameter);
        Assert.DoesNotContain("preserve-me", exception.Message);
    }

    [Theory]
    [InlineData("""{"type":"configuration_update","reasoning":{"effort":null}}""")]
    [InlineData("""{"type":"configuration_update","reasoning":{"effort":4}}""")]
    [InlineData("""{"type":"configuration_update","reasoning":{"effort":""}}""")]
    [InlineData("""{"type":"configuration_update","reasoning":null}""")]
    [InlineData("""{"type":"configuration_update","reasoning":[]}""")]
    [InlineData("""{"type":"configuration_update","reasoning":{"effort":"low","opaque":"x"}}""")]
    [InlineData("""{"type":"configuration_update","reasoning":{"effort":"low"},"opaque":"x"}""")]
    public void Invalid_configuration_update_shapes_are_rejected(string item)
    {
        var exception = Assert.Throws<ProtocolAdapterException>(() => new ResponsesConversationReplayStore().PreparePortableRequest(
            """{"model":"m","input":[{"role":"user","content":"keep"},""" + item + "]}",
            "codex/model", "key", includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true, allowNativeOnlyItems: true));

        Assert.Equal("invalid_native_input_item", exception.Code);
        Assert.Equal("input[1]", exception.Parameter);
    }

    [Fact]
    public void Chat_adapter_projects_latest_configuration_update_and_preserves_other_reasoning_settings()
    {
        const string request = """{"model":"m","reasoning":{"effort":"high","summary":"detailed"},"input":[{"type":"configuration_update","reasoning":{"effort":"low"}},{"role":"user","content":"hi"},{"type":"configuration_update","reasoning":{"effort":"minimal"}}]}""";
        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.Equal("minimal", chat.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.DoesNotContain("configuration_update", chat.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("hi", chat.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    private static string Response(string id, bool streaming)
    {
        var response = $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""";
        return streaming
            ? "data: {\"type\":\"response.completed\",\"response\":" + response + "}\n\n"
            : response;
    }
}
