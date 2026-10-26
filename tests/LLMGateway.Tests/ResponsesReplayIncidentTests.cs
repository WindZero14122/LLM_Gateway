using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesReplayIncidentTests
{
    [Fact]
    public void Mixed_fifty_item_history_with_plain_agent_messages_is_portable_to_another_route()
    {
        var input = new JsonArray();
        for (var index = 0; index < 25; index++)
        {
            input.Add(new JsonObject
            {
                ["type"] = "message",
                ["role"] = index % 2 == 0 ? "user" : "assistant",
                ["content"] = $"message-{index}"
            });
        }

        for (var index = 0; index < 6; index++)
        {
            input.Add(new JsonObject { ["type"] = "reasoning", ["id"] = $"reasoning-{index}", ["summary"] = "opaque" });
        }

        for (var index = 0; index < 2; index++)
        {
            input.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = $"call-{index}", ["name"] = "lookup", ["arguments"] = "{}" });
            input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = $"call-{index}", ["output"] = $"result-{index}" });
        }

        input.Add(PlainAgentMessage("agent:planner", "agent:executor", "handoff-one"));
        input.Add(PlainAgentMessage("agent:executor", "agent:planner", "handoff-two"));

        // Thirteen harmless, request-local markers cover the item classes seen in
        // Codex input without persisting them into the portable conversation.
        for (var index = 0; index < 5; index++)
        {
            input.Add(new JsonObject { ["type"] = "tool_search_call", ["call_id"] = $"search-{index}", ["arguments"] = "{}" });
            input.Add(new JsonObject { ["type"] = "tool_search_output", ["call_id"] = $"search-{index}", ["tools"] = new JsonArray() });
        }
        for (var index = 0; index < 3; index++)
        {
            input.Add(new JsonObject { ["type"] = "additional_tools", ["tools"] = new JsonArray() });
        }

        Assert.Equal(50, input.Count);
        var request = new JsonObject { ["model"] = "test", ["input"] = input };
        var store = new ResponsesConversationReplayStore();

        var prepared = store.PreparePortableRequest(
            request.ToJsonString(), "commandcode/deepseek", "partition", includeNativeToolReasoning: false);

        using var portable = JsonDocument.Parse(prepared.PortableRequestJson);
        var portableInput = portable.RootElement.GetProperty("input");
        Assert.Equal(31, portableInput.GetArrayLength());
        Assert.Equal(25, portableInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "message" &&
            item.GetProperty("content").ValueKind == JsonValueKind.String));
        Assert.Equal(2, portableInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call"));
        Assert.Equal(2, portableInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call_output"));

        var agentMessages = portableInput.EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "message" &&
                           item.GetProperty("content").ValueKind == JsonValueKind.Array)
            .ToArray();
        Assert.Equal(2, agentMessages.Length);
        Assert.Contains("agent:planner to agent:executor", agentMessages[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("handoff-one", agentMessages[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("agent:executor to agent:planner", agentMessages[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("handoff-two", agentMessages[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("reasoning", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("tool_search", prepared.PortableRequestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("additional_tools", prepared.PortableRequestJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_type_after_stripped_reasoning_reports_original_index_without_echoing_type()
    {
        var request = """{"model":"test","input":[{"type":"message","role":"user","content":"safe"},{"type":"reasoning","summary":"opaque"},{"type":"PRIVATE_SECRET_unknown","payload":"must not echo"}]}""";
        var store = new ResponsesConversationReplayStore();

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest(request, "vendor/model", "partition", includeNativeToolReasoning: false));

        Assert.Equal("unsupported_conversation_replay", exception.Code);
        Assert.Contains("input[2]", exception.Parameter, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_SECRET", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_SECRET", exception.Parameter, StringComparison.Ordinal);
    }

    [Fact]
    public void Encrypted_agent_message_is_blocked_instead_of_replaying_its_plaintext_header()
    {
        const string request = """{"model":"test","input":[{"type":"agent_message","author":"agent:planner","recipient":"agent:executor","content":[{"type":"input_text","text":"Task handoff header."},{"type":"encrypted_content","encrypted_content":"opaque-payload"}]}]}""";
        var store = new ResponsesConversationReplayStore();

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            store.PreparePortableRequest(request, "vendor/model", "partition", includeNativeToolReasoning: false));

        Assert.Equal("opaque_agent_message_not_portable", exception.Code);
        Assert.DoesNotContain("Task handoff header", exception.Message, StringComparison.Ordinal);
    }

    private static JsonObject PlainAgentMessage(string author, string recipient, string body)
        => new()
        {
            ["type"] = "agent_message",
            ["author"] = author,
            ["recipient"] = recipient,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = body })
        };
}
