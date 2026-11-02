using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesAgentMessageReplayTests
{
    private const string AgentMessage = """{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Inspect the repository."}]}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cross_route_plaintext_identity_uses_portable_history_but_same_route_stays_native(bool titleRequest)
    {
        const string item = """{"id":"agent-source-id","type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Inspect the repository."}]}""";
        var request = $$"""{"model":"m","input":[{"role":"user","content":"Before"},{{item}},{"role":"user","content":"After"}]}""";
        var store = new ResponsesConversationReplayStore();
        var source = store.PreparePortableRequest(request, "codex/source", "key", true, true, allowNativeOnlyItems: true);
        Assert.True(store.TryStorePortableCompleted(source,
            """{"id":"resp-source","object":"response","status":"completed","output":[]}""", false, "codex/source", "key"));
        Assert.True(store.TryStorePortableCompleted("""{"model":"m","input":"Target history"}""",
            """{"id":"resp-target","object":"response","status":"completed","output":[]}""", false, "codex/target", "key"));
        var targetRequest = titleRequest
            ? request.Replace("\"model\":\"m\"", "\"model\":\"gpt-6-luna\",\"client_metadata\":{\"x-codex-turn-metadata\":\"{\\\"thread_source\\\":\\\"thread_title\\\"}\"}")
            : request;
        var target = store.PreparePortableRequest(targetRequest, "codex/target", "key", true, true, allowNativeOnlyItems: true);
        using var upstream = JsonDocument.Parse(target.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input");
        Assert.Equal(3, input.GetArrayLength());
        Assert.Equal("Before", input[0].GetProperty("content").GetString());
        AssertPortableAgentMessage(input[1]);
        Assert.Equal("After", input[2].GetProperty("content").GetString());
        Assert.DoesNotContain("agent-source-id", target.UpstreamRequestJson);
        Assert.True(target.IsPortable);
        var withPrevious = targetRequest.Replace("\"input\":", "\"previous_response_id\":\"resp-target\",\"input\":");
        var rebuilt = store.PreparePortableRequest(withPrevious, "codex/target", "key", true, true, allowNativeOnlyItems: true);
        Assert.DoesNotContain("agent-source-id", rebuilt.UpstreamRequestJson);
        Assert.DoesNotContain("previous_response_id", rebuilt.UpstreamRequestJson);
        Assert.Contains("Target history", rebuilt.UpstreamRequestJson);
        var sameRoute = store.PreparePortableRequest(request, "codex/source", "key", true, true, allowNativeOnlyItems: true);
        Assert.Contains("agent-source-id", sameRoute.UpstreamRequestJson);
        var separatePartition = store.PreparePortableRequest(request, "codex/target", "other-key", true, true, allowNativeOnlyItems: true);
        Assert.Contains("agent-source-id", separatePartition.UpstreamRequestJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Portable_agent_conflict_does_not_hide_later_encrypted_conflict(bool includeCleartextHeader)
    {
        var plain = AgentMessage.Replace("{\"type\":\"agent_message\"", "{\"id\":\"plain-source\",\"type\":\"agent_message\"");
        var header = includeCleartextHeader ? """{"type":"input_text","text":"Header is not the task body."},""" : "";
        var encrypted = $$"""{"type":"agent_message","author":"/root","recipient":"/root/worker","content":[{{header}}{"type":"encrypted_content","encrypted_content":"private-source-task"}]}""";
        var request = $$"""{"model":"m","input":[{{plain}},{{encrypted}}]}""";
        var store = new ResponsesConversationReplayStore();
        var source = store.PreparePortableRequest(request, "source", "key", true, true, allowNativeOnlyItems: true);
        Assert.True(store.TryStorePortableCompleted(source,
            """{"id":"resp-mixed","object":"response","status":"completed","output":[]}""", false, "source", "key"));
        var error = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            request, "target", "key", true, true, allowNativeOnlyItems: true));
        Assert.Equal("native_item_source_mismatch", error.Code);
        Assert.DoesNotContain("private-source-task", error.Message);
    }

    [Fact]
    public void Portable_request_converts_plaintext_agent_message_and_first_party_keeps_native_item()
    {
        var request = $$"""{"model":"m","input":[{{AgentMessage}}]}""";
        var store = new ResponsesConversationReplayStore();

        var portable = store.PreparePortableRequest(request, "vendor/model", "key", includeNativeToolReasoning: false);
        using var portableUpstream = JsonDocument.Parse(portable.UpstreamRequestJson);
        AssertPortableAgentMessage(portableUpstream.RootElement.GetProperty("input")[0]);
        Assert.True(portable.IsPortable);

        var thirdPartyResponses = store.PreparePortableRequest(
            request,
            "vendor/responses-model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true);
        using var thirdParty = JsonDocument.Parse(thirdPartyResponses.UpstreamRequestJson);
        AssertPortableAgentMessage(thirdParty.RootElement.GetProperty("input")[0]);

        var native = store.PreparePortableRequest(
            request,
            "codex/model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);
        using var nativeUpstream = JsonDocument.Parse(native.UpstreamRequestJson);
        Assert.Equal("agent_message", nativeUpstream.RootElement.GetProperty("input")[0].GetProperty("type").GetString());
    }

    [Fact]
    public void Portable_conversion_concatenates_all_text_blocks_in_source_order()
    {
        const string request = """{"model":"m","input":[{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"First block. "},{"type":"input_text","text":"Second block."}]}]}""";

        var prepared = new ResponsesConversationReplayStore().PreparePortableRequest(request, "vendor/model", "key", false);

        using var json = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var text = json.RootElement.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("First block. Second block.", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{}]")]
    [InlineData("[{\"type\":\"input_text\",\"text\":17}]")]
    [InlineData("[{\"type\":\"unknown\",\"text\":\"must not disappear\"}]")]
    public void Invalid_or_unsupported_content_blocks_are_rejected(string contentJson)
    {
        var request = $$"""{"model":"m","input":[{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":{{contentJson}}}]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() => new ResponsesConversationReplayStore().PreparePortableRequest(
            request,
            "vendor/model",
            "key",
            includeNativeToolReasoning: false));

        Assert.Equal("invalid_protocol_payload", exception.Code);
    }

    [Fact]
    public void Compatibility_off_converts_full_input_for_third_party_and_native_opt_in_preserves_first_party()
    {
        var request = $$"""{"model":"m","input":[{{AgentMessage}}]}""";
        var store = new ResponsesConversationReplayStore();

        using var portable = JsonDocument.Parse(store.PrepareRequest(request, "vendor/model", statelessUpstream: true));
        AssertPortableAgentMessage(portable.RootElement.GetProperty("input")[0]);

        using var native = JsonDocument.Parse(store.PrepareRequest(
            request,
            "codex/model",
            statelessUpstream: false,
            preserveNativeAgentMessages: true));
        Assert.Equal("agent_message", native.RootElement.GetProperty("input")[0].GetProperty("type").GetString());
    }

    [Fact]
    public void Same_route_keeps_agent_message_native_while_route_switch_replays_portable_snapshot()
    {
        var store = new ResponsesConversationReplayStore();
        const string initial = """{"model":"m","input":"Start task."}""";
        const string response = """{"id":"resp_agent","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Acknowledged."}]}]}""";
        Assert.True(store.TryStorePortableCompleted(initial, response, streaming: false, "codex/model", "key"));

        var continuation = $$"""{"model":"m","previous_response_id":"resp_agent","input":[{{AgentMessage}}]}""";
        var sameRoute = store.PreparePortableRequest(
            continuation,
            "codex/model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);
        using var native = JsonDocument.Parse(sameRoute.UpstreamRequestJson);
        Assert.Equal("agent_message", native.RootElement.GetProperty("input")[0].GetProperty("type").GetString());

        var switchedRoute = store.PreparePortableRequest(continuation, "vendor/model", "key", includeNativeToolReasoning: false);
        using var portable = JsonDocument.Parse(switchedRoute.UpstreamRequestJson);
        var input = portable.RootElement.GetProperty("input");
        Assert.Equal(3, input.GetArrayLength());
        AssertPortableAgentMessage(input[2]);
        Assert.Contains("Acknowledged.", switchedRoute.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Chat_conversion_exposes_agent_message_text_and_attribution()
    {
        var request = $$"""{"model":"m","input":[{{AgentMessage}}]}""";
        var prepared = new ResponsesConversationReplayStore().PreparePortableRequest(
            request,
            "vendor/model",
            "key",
            includeNativeToolReasoning: false);

        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(prepared.UpstreamRequestJson, "upstream"));
        var message = Assert.Single(chat.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal("user", message.GetProperty("role").GetString());
        var text = ReadChatMessageText(message);
        Assert.Contains("agent:planner", text, StringComparison.Ordinal);
        Assert.Contains("agent:executor", text, StringComparison.Ordinal);
        Assert.Contains("Inspect the repository.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void First_party_keeps_encrypted_agent_message_native_but_never_stores_it_in_portable_history()
    {
        const string encrypted = """{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Message Type: MESSAGE\nTask name: agent:executor\nSender: agent:planner\nPayload:\n"},{"type":"encrypted_content","encrypted_content":"opaque-agent-payload"}]}""";
        var request = $$"""{"model":"m","input":[{{encrypted}}]}""";
        var store = new ResponsesConversationReplayStore();
        var prepared = store.PreparePortableRequest(
            request,
            "codex/model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);

        Assert.Contains("opaque-agent-payload", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-agent-payload", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.False(prepared.IsPortable);
        const string response = """{"id":"resp_encrypted_agent","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Acknowledged."}]}]}""";
        Assert.True(store.TryStorePortableCompleted(prepared, response, streaming: false, "codex/model", "key"));

        var continuation = $$"""{"model":"m","previous_response_id":"resp_encrypted_agent","input":[{{encrypted}}]}""";
        var sameRoute = store.PreparePortableRequest(
            continuation,
            "codex/model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);
        Assert.Contains("opaque-agent-payload", sameRoute.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-agent-payload", sameRoute.PortableRequestJson, StringComparison.Ordinal);

        var userOnlyContinuation = """{"model":"m","previous_response_id":"resp_encrypted_agent","input":"Continue the task."}""";
        var sameRouteUserOnly = store.PreparePortableRequest(
            userOnlyContinuation,
            "codex/model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);
        Assert.Equal(userOnlyContinuation, sameRouteUserOnly.UpstreamRequestJson);
        Assert.DoesNotContain("opaque-agent-payload", sameRouteUserOnly.PortableRequestJson, StringComparison.Ordinal);

        const string userOnlyResponse = """{"id":"resp_encrypted_agent_user_only","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Continuing."}]}]}""";
        Assert.True(store.TryStorePortableCompleted(sameRouteUserOnly, userOnlyResponse, streaming: false, "codex/model", "key"));

        var historyBoundary = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            userOnlyContinuation,
            "vendor/model",
            "key",
            includeNativeToolReasoning: false,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: false));

        var exception = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            continuation,
            "vendor/model",
            "key",
            includeNativeToolReasoning: false,
            preserveNativeIfSameRoute: false,
            allowNativeOnlyItems: false));

        Assert.Equal("opaque_agent_message_not_portable", exception.Code);
    }

    [Fact]
    public void Rejects_malformed_agent_message_payload_with_protocol_error()
    {
        const string request = """{"model":"m","input":[{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[] }]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() => new ResponsesConversationReplayStore().PreparePortableRequest(
            request,
            "vendor/model",
            "key",
            includeNativeToolReasoning: false));

        Assert.Equal("invalid_protocol_payload", exception.Code);
    }

    [Fact]
    public void Encrypted_message_without_item_id_tracks_source_route_inside_its_authentication_partition()
    {
        const string request = """{"model":"m","input":[{"type":"agent_message","author":"/root","recipient":"/root/worker","content":[{"type":"encrypted_content","encrypted_content":"source-private-task"}]}]}""";
        const string response = """{"id":"resp-private","object":"response","status":"completed","output":[]}""";
        var store = new ResponsesConversationReplayStore();
        var source = store.PreparePortableRequest(request, "codex/account-a", "key-a", true, true, allowNativeOnlyItems: true);
        Assert.True(store.TryStorePortableCompleted(source, response, false, "codex/account-a", "key-a"));

        var mismatch = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            request, "codex/account-b", "key-a", true, true, allowNativeOnlyItems: true));
        Assert.Equal("native_item_source_mismatch", mismatch.Code);
        Assert.DoesNotContain("source-private-task", mismatch.Message, StringComparison.Ordinal);

        var separatePartition = store.PreparePortableRequest(request, "codex/account-b", "key-b", true, true, allowNativeOnlyItems: true);
        Assert.Equal(request, separatePartition.UpstreamRequestJson);
        Assert.DoesNotContain("source-private-task", separatePartition.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Encrypted_agent_message_does_not_require_an_unrelated_preceding_reasoning_item()
    {
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"old-reasoning","encrypted_content":"unverified-old-reasoning"},{"type":"agent_message","author":"/root","recipient":"/root/worker","content":[{"type":"encrypted_content","encrypted_content":"private-agent-task"}]}]}""";
        var prepared = new ResponsesConversationReplayStore().PreparePortableRequest(
            request, "codex/model", "key", true, true, allowNativeOnlyItems: true);

        Assert.False(prepared.IsPortable);
        Assert.DoesNotContain("unverified-old-reasoning", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.Contains("private-agent-task", prepared.UpstreamRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private-agent-task", prepared.PortableRequestJson, StringComparison.Ordinal);
        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        Assert.Equal("agent_message", Assert.Single(upstream.RootElement.GetProperty("input").EnumerateArray()).GetProperty("type").GetString());
    }

    [Fact]
    public void Encrypted_agent_message_survives_native_rebuild_without_entering_portable_history()
    {
        const string encrypted = """{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Message handoff."},{"type":"encrypted_content","encrypted_content":"private-agent-payload"}]}""";
        const string request = """{"model":"m","instructions":"Keep the task context.","input":[{"type":"reasoning","id":"rs1","encrypted_content":"self-contained-reasoning"},{"type":"function_call","call_id":"call-1","name":"inspect","arguments":"{}"},{"type":"function_call_output","call_id":"call-1","output":"done"},{"type":"message","role":"assistant","content":"After the tool."},""" + encrypted + "]}";

        var prepared = new ResponsesConversationReplayStore().PreparePortableRequest(
            request,
            "codex/model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true);

        Assert.False(prepared.IsPortable);
        Assert.Equal(1, prepared.NativeAgentMessageCount);
        Assert.DoesNotContain("private-agent-payload", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.Contains("private-agent-payload", prepared.UpstreamRequestJson, StringComparison.Ordinal);

        using var upstream = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var input = upstream.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("message", input[0].GetProperty("type").GetString());
        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        Assert.Equal("function_call_output", input[3].GetProperty("type").GetString());
        Assert.Equal("message", input[4].GetProperty("type").GetString());
        Assert.Equal("agent_message", input[5].GetProperty("type").GetString());
    }

    [Fact]
    public void Encrypted_agent_message_does_not_bypass_cross_route_tool_reasoning_provenance()
    {
        var store = new ResponsesConversationReplayStore();
        const string priorRequest = """{"model":"m","input":"prior"}""";
        const string priorResponse = """{"id":"resp-other-route","object":"response","status":"completed","output":[{"type":"function_call","call_id":"call-conflict","name":"inspect","arguments":"{}"}]}""";
        Assert.True(store.TryStoreCompleted(priorRequest, priorResponse, false, "vendor/model", "key"));

        const string agent = """{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"encrypted_content","encrypted_content":"private-agent-payload"}]}""";
        const string request = """{"model":"m","input":[{"type":"reasoning","id":"rs-conflict","encrypted_content":"other-route-reasoning"},{"type":"function_call","call_id":"call-conflict","name":"inspect","arguments":"{}"},{"type":"function_call_output","call_id":"call-conflict","output":"done"},""" + agent + "]}";

        var exception = Assert.Throws<ProtocolAdapterException>(() => store.PreparePortableRequest(
            request,
            "codex/model",
            "key",
            includeNativeToolReasoning: true,
            preserveNativeIfSameRoute: true,
            allowNativeOnlyItems: true));

        Assert.Equal("native_tool_context_unavailable", exception.Code);
        Assert.DoesNotContain("private-agent-payload", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Switched_route_keeps_agent_message_prefix_stable_across_three_requests()
    {
        var store = new ResponsesConversationReplayStore();
        const string initial = """{"model":"m","input":"Start task."}""";
        const string sourceResponse = """{"id":"resp_source","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Acknowledged."}]}]}""";
        Assert.True(store.TryStorePortableCompleted(initial, sourceResponse, streaming: false, "codex/model", "key"));

        var firstRequest = $$"""{"model":"m","previous_response_id":"resp_source","input":[{{AgentMessage}}]}""";
        var first = store.PreparePortableRequest(firstRequest, "vendor/model", "key", includeNativeToolReasoning: false);
        AssertPortablePrefixAppearsOnce(first.PortableRequestJson);
        const string firstResponse = """{"id":"resp_vendor_1","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"First answer."}]}]}""";
        Assert.True(store.TryStorePortableCompleted(first.PortableRequestJson, firstResponse, streaming: false, "vendor/model", "key"));

        var second = store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp_vendor_1","input":"Continue 2."}""", "vendor/model", "key", includeNativeToolReasoning: false);
        AssertPortablePrefixAppearsOnce(second.PortableRequestJson);
        AssertPrefixItemsEqual(first.PortableRequestJson, second.PortableRequestJson);
        const string secondResponse = """{"id":"resp_vendor_2","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Second answer."}]}]}""";
        Assert.True(store.TryStorePortableCompleted(second.PortableRequestJson, secondResponse, streaming: false, "vendor/model", "key"));

        var third = store.PreparePortableRequest("""{"model":"m","previous_response_id":"resp_vendor_2","input":"Continue 3."}""", "vendor/model", "key", includeNativeToolReasoning: false);
        AssertPortablePrefixAppearsOnce(third.PortableRequestJson);
        AssertPrefixItemsEqual(second.PortableRequestJson, third.PortableRequestJson);
    }

    private static void AssertPortableAgentMessage(JsonElement item)
    {
        Assert.Equal("message", item.GetProperty("type").GetString());
        Assert.Equal("user", item.GetProperty("role").GetString());
        var text = item.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("agent:planner", text, StringComparison.Ordinal);
        Assert.Contains("agent:executor", text, StringComparison.Ordinal);
        Assert.Contains("Inspect the repository.", text, StringComparison.Ordinal);
    }

    private static string ReadChatMessageText(JsonElement message)
    {
        var content = message.GetProperty("content");
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        return string.Join("\n", content.EnumerateArray().Select(item => item.GetProperty("text").GetString()));
    }

    private static void AssertPortablePrefixAppearsOnce(string portableJson)
    {
        using var document = JsonDocument.Parse(portableJson);
        var input = document.RootElement.GetProperty("input");
        var matchingItems = input.EnumerateArray().Where(item =>
            item.GetProperty("type").GetString() == "message" &&
            item.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("Agent message from agent:planner to agent:executor:", StringComparison.Ordinal));
        Assert.Single(matchingItems);
    }

    private static void AssertPrefixItemsEqual(string earlierRequest, string laterRequest)
    {
        using var earlier = JsonDocument.Parse(earlierRequest);
        using var later = JsonDocument.Parse(laterRequest);
        var earlierItems = earlier.RootElement.GetProperty("input").EnumerateArray().ToArray();
        var laterItems = later.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.True(laterItems.Length >= earlierItems.Length);
        for (var index = 0; index < earlierItems.Length; index++)
        {
            Assert.Equal(earlierItems[index].GetRawText(), laterItems[index].GetRawText());
        }
    }
}
