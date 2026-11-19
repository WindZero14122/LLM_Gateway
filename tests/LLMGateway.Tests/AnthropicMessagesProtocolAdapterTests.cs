using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class AnthropicMessagesProtocolAdapterTests
{
    [Fact]
    public void ChatRequest_RoundTripsTextToolAndImageBlocks()
    {
        const string request = """{"model":"public","messages":[{"role":"system","content":"rules"},{"role":"user","content":[{"type":"text","text":"look"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AA=="}}]},{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{\"q\":\"x\"}"}}]},{"role":"tool","tool_call_id":"call-1","content":"found"}],"tools":[{"type":"function","function":{"name":"lookup","description":"Search","parameters":{"type":"object","properties":{"q":{"type":"string"}}}}}],"max_tokens":128,"temperature":0.2,"top_p":0.8,"stop":["END"],"stream":false,"metadata":{"user_id":"user-7"}}""";

        var anthropic = Json(AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(request, "claude-test"));
        Assert.Equal("claude-test", anthropic.RootElement.GetProperty("model").GetString());
        Assert.Equal("rules", anthropic.RootElement.GetProperty("system").GetString());
        Assert.Equal(128, anthropic.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("user-7", anthropic.RootElement.GetProperty("metadata").GetProperty("user_id").GetString());
        var messages = anthropic.RootElement.GetProperty("messages");
        Assert.Equal("image", messages[0].GetProperty("content")[1].GetProperty("type").GetString());
        Assert.Equal("tool_use", messages[1].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("tool_result", messages[2].GetProperty("content")[0].GetProperty("type").GetString());

        const string response = """{"id":"msg_1","content":[{"type":"text","text":"hello"}],"stop_reason":"end_turn","usage":{"input_tokens":5,"cache_read_input_tokens":2,"cache_creation_input_tokens":3,"output_tokens":4}}""";
        var chat = Json(AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(response, "public"));
        Assert.Equal("hello", chat.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(10, chat.RootElement.GetProperty("usage").GetProperty("prompt_tokens").GetInt64());
    }

    [Fact]
    public void AnthropicUsage_NormalizesCacheAndTotalCounts()
    {
        using var doc = JsonDocument.Parse("""{"input_tokens":8,"cache_read_input_tokens":2,"cache_creation_input_tokens":3,"output_tokens":5}""");
        var tokens = AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(doc.RootElement);
        Assert.Equal(13, tokens.InputTokens);
        Assert.Equal(2, tokens.CachedReadTokens);
        Assert.Equal(3, tokens.CacheWriteTokens);
        Assert.Equal(5, tokens.OutputTokens);
        Assert.Equal(18, tokens.TotalTokens);
    }

    [Fact]
    public void AnthropicRequest_MapsToolUseToolResultAndThinkingWithoutSignature()
    {
        const string request = """{"model":"claude","system":[{"type":"text","text":"rules"}],"messages":[{"role":"assistant","content":[{"type":"thinking","thinking":"plan"},{"type":"tool_use","id":"tool-1","name":"lookup","input":{"key":"v"}}]},{"role":"user","content":[{"type":"tool_result","tool_use_id":"tool-1","content":[{"type":"text","text":"prior"}]}]}],"tools":[{"name":"lookup","input_schema":{"type":"object","properties":{"key":{"type":"string"}}}}]}""";
        var chat = Json(AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(request, "public"));
        var messages = chat.RootElement.GetProperty("messages");
        Assert.Equal("rules", messages[0].GetProperty("content").GetString());
        Assert.Equal("plan", messages[1].GetProperty("reasoning_content").GetString());
        Assert.Equal("tool-1", messages[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("{\"key\":\"v\"}", messages[1].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("tool-1", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("lookup", chat.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());

        const string response = """{"id":"msg_tools","content":[{"type":"tool_use","id":"tool-1","name":"lookup","input":{"key":"v"}}],"stop_reason":"tool_use"}""";
        var convertedResponse = Json(AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(response, "public"));
        Assert.Equal("tool_calls", convertedResponse.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public void ResponsesRequestAndResponse_RoundTripText()
    {
        const string request = """{"model":"public","instructions":"be brief","input":"hello","max_output_tokens":64,"tools":[{"type":"function","name":"lookup","parameters":{"type":"object","properties":{}}}]}""";
        var anthropic = Json(AnthropicMessagesProtocolAdapter.ResponsesToAnthropicMessages(request, "claude-test"));
        Assert.Equal("be brief", anthropic.RootElement.GetProperty("system").GetString());
        Assert.Equal("hello", anthropic.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString());
        const string response = """{"id":"msg_1","content":[{"type":"text","text":"done"}],"stop_reason":"end_turn","usage":{"input_tokens":2,"output_tokens":3}}""";
        var converted = Json(AnthropicMessagesProtocolAdapter.AnthropicMessagesToResponses(response, "public", out _));
        Assert.Equal("completed", converted.RootElement.GetProperty("status").GetString());
        Assert.Contains("done", converted.RootElement.GetRawText());
    }

    [Fact]
    public void AnthropicStreamToChat_CompletesOnlyAfterMessageStop()
    {
        var adapter = new AnthropicMessagesChatCompletionsStreamAdapter("public");
        var output = new List<ServerSentEvent>();
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"type":"message_start","message":{"id":"msg_1","usage":{"input_tokens":2}}}""", "message_start")));
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hi"}}""", "content_block_delta")));
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}""", "message_delta")));
        Assert.Equal(2, adapter.Tokens.InputTokens);
        Assert.Equal(3, adapter.Tokens.OutputTokens);
        Assert.Equal(5, adapter.Tokens.TotalTokens);
        Assert.False(adapter.Completed);
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"type":"message_stop"}""", "message_stop")));
        Assert.True(adapter.Completed);
        Assert.False(adapter.HasError);
        Assert.Contains(output, item => item.IsDone);

        var truncated = new AnthropicMessagesChatCompletionsStreamAdapter("public");
        truncated.Convert(new ServerSentEvent("""{"type":"message_start","message":{"id":"msg_2"}}""", "message_start"));
        var terminal = truncated.Complete();
        Assert.True(truncated.HasError);
        Assert.DoesNotContain(terminal, item => item.Data.Contains("finish_reason\":\"stop", StringComparison.Ordinal));

        var missingDelta = new AnthropicMessagesChatCompletionsStreamAdapter("public");
        missingDelta.Convert(new ServerSentEvent("""{"type":"message_start","message":{"id":"msg_3"}}""", "message_start"));
        missingDelta.Convert(new ServerSentEvent("""{"type":"message_stop"}""", "message_stop"));
        Assert.True(missingDelta.HasError);
    }

    [Fact]
    public void ChatStreamWithoutFinishReason_FailsWithoutSyntheticTerminal()
    {
        var adapter = new ChatCompletionsAnthropicMessagesStreamAdapter("public");
        var chunks = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"role":"assistant","content":"partial"},"finish_reason":null}]}"""));
        var terminal = adapter.Complete();

        Assert.True(adapter.HasError);
        Assert.DoesNotContain(chunks.Concat(terminal), item => item.Event == "message_stop");
    }

    [Theory]
    [InlineData("max_tokens", true, "response.incomplete")]
    [InlineData("model_context_window_exceeded", true, "response.incomplete")]
    [InlineData("refusal", true, "response.incomplete")]
    [InlineData("end_turn", true, "response.completed")]
    [InlineData("end_turn", false, "response.failed")]
    public void Anthropic_bridge_preserves_the_terminal_state_and_requires_message_stop(
        string reason, bool hasMessageStop, string expectedTerminal)
    {
        var chat = new AnthropicMessagesChatCompletionsStreamAdapter("public");
        var responses = new ChatCompletionsResponsesStreamAdapter("public", collectTrailingUsage: true);
        var output = new List<ServerSentEvent>();
        void Push(string json) => output.AddRange(chat.Convert(new ServerSentEvent(json)).SelectMany(responses.Convert));

        Push("""{"type":"message_start","message":{"id":"msg_test","usage":{"input_tokens":2}}}""");
        Push("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial reply"}}""");
        Push(JsonSerializer.Serialize(new { type = "message_delta", delta = new { stop_reason = reason }, usage = new { output_tokens = 3 } }));
        Assert.DoesNotContain(output, item => item.Event is "response.completed" or "response.incomplete" or "response.failed");
        if (hasMessageStop) Push("""{"type":"message_stop"}""");
        output.AddRange(chat.Complete().SelectMany(responses.Convert));
        output.AddRange(responses.Complete());

        var terminal = Assert.Single(output, item => item.Event is "response.completed" or "response.incomplete" or "response.failed");
        Assert.Equal(expectedTerminal, terminal.Event);
        Assert.Contains(output, item => item.Event == "response.output_text.delta" && item.Data.Contains("partial reply", StringComparison.Ordinal));
    }

    [Fact]
    public void ChatStream_WaitsForUsageChunkAfterFinishReason()
    {
        var adapter = new ChatCompletionsAnthropicMessagesStreamAdapter("public");
        var finish = adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"stop"}]}"""));
        Assert.True(adapter.HasPendingFinishReason);
        Assert.False(adapter.Completed);
        Assert.DoesNotContain(finish, item => item.Event == "message_stop");

        adapter.Convert(new ServerSentEvent("""{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":3}}}"""));
        var terminal = adapter.Complete();

        Assert.True(adapter.Completed);
        Assert.Equal(10, adapter.Tokens.InputTokens);
        Assert.Equal(3, adapter.Tokens.CachedReadTokens);
        Assert.Equal(2, adapter.Tokens.OutputTokens);
        Assert.Contains(terminal, item => item.Event == "message_delta" && item.Data.Contains("\"input_tokens\":7", StringComparison.Ordinal));
    }

    [Fact]
    public void ChatStream_AccumulatesFragmentedToolNameAndRejectsInvalidArguments()
    {
        var adapter = new ChatCompletionsAnthropicMessagesStreamAdapter("public");
        var output = new List<ServerSentEvent>();
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"look"}}]},"finish_reason":null}]}""")));
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"up","arguments":"{\"x\":1}"}}]},"finish_reason":null}]}""")));
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""")));

        Assert.False(adapter.HasError);
        Assert.Contains(output, item => item.Event == "content_block_start" && item.Data.Contains("\"name\":\"lookup\"", StringComparison.Ordinal));

        var invalid = new ChatCompletionsAnthropicMessagesStreamAdapter("public");
        invalid.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-2","function":{"name":"lookup","arguments":"{bad"}}]},"finish_reason":null}]}"""));
        var terminal = invalid.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""")).Concat(invalid.Complete()).ToArray();
        Assert.True(invalid.HasError);
        Assert.DoesNotContain(terminal, item => item.Event == "message_stop");
    }

    [Fact]
    public void ChatStream_EmitsAnthropicMessageAndToolEvents()
    {
        var adapter = new ChatCompletionsAnthropicMessagesStreamAdapter("public");
        var output = new List<ServerSentEvent>();
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"role":"assistant","content":"hi"},"finish_reason":null}]}""")));
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{\"x\":"}}]},"finish_reason":null}]}""")));
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"1}"}}]},"finish_reason":null}]}""")));
        output.AddRange(adapter.Convert(new ServerSentEvent("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""")));
        output.AddRange(adapter.Complete());
        Assert.True(adapter.Completed);
        Assert.False(adapter.HasError);
        Assert.Contains(output, item => item.Event == "message_start");
        Assert.Contains(output, item => item.Event == "content_block_delta" && item.Data.Contains("text_delta", StringComparison.Ordinal));
        Assert.Contains(output, item => item.Event == "content_block_delta" && item.Data.Contains("input_json_delta", StringComparison.Ordinal));
        Assert.Contains(output, item => item.Event == "message_stop");
    }

    [Fact]
    public void ErrorEnvelopes_AreConvertedWithoutEchoingBody()
    {
        var anthropic = Json(AnthropicMessagesProtocolAdapter.OpenAiErrorToAnthropicError("""{"error":{"message":"safe","type":"invalid_request_error"},"trace":"secret"}"""));
        Assert.Equal("error", anthropic.RootElement.GetProperty("type").GetString());
        Assert.Equal("safe", anthropic.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.DoesNotContain("secret", anthropic.RootElement.GetRawText());
        var openAi = Json(AnthropicMessagesProtocolAdapter.AnthropicErrorToOpenAiError("""{"type":"error","error":{"type":"overloaded_error","message":"busy"}}"""));
        Assert.Equal("busy", openAi.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void ParallelToolSettings_AreMappedBothDirections()
    {
        var chat = Json(AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(
            """{"model":"claude","messages":[{"role":"user","content":"x"}],"tools":[{"name":"lookup","input_schema":{"type":"object"}}],"tool_choice":{"type":"auto","disable_parallel_tool_use":true}}""", "public"));
        Assert.False(chat.RootElement.GetProperty("parallel_tool_calls").GetBoolean());

        var anthropic = Json(AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(
            """{"model":"public","messages":[{"role":"user","content":"x"}],"tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],"parallel_tool_calls":false}""", "claude"));
        Assert.True(anthropic.RootElement.GetProperty("tool_choice").GetProperty("disable_parallel_tool_use").GetBoolean());
    }

    [Fact]
    public void MultipleSystemMessages_UseAnthropicTextBlocks()
    {
        var anthropic = Json(AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(
            """{"model":"public","messages":[{"role":"system","content":"first"},{"role":"developer","content":"second"},{"role":"user","content":"x"}]}""", "claude"));

        var system = anthropic.RootElement.GetProperty("system");
        Assert.Equal(2, system.GetArrayLength());
        Assert.Equal("text", system[0].GetProperty("type").GetString());
        Assert.Equal("first", system[0].GetProperty("text").GetString());
        Assert.Equal("second", system[1].GetProperty("text").GetString());
    }

    [Fact]
    public void NonStreamingChatResponse_MapsStopReasonAndUsage()
    {
        const string response = """{"id":"chatcmpl-1","choices":[{"message":{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":3}}}""";

        var anthropic = Json(AnthropicMessagesProxy.ChatResponseToMessages(response, "public"));

        Assert.Equal("tool_use", anthropic.RootElement.GetProperty("stop_reason").GetString());
        Assert.Equal(7, anthropic.RootElement.GetProperty("usage").GetProperty("input_tokens").GetInt64());
        Assert.Equal(3, anthropic.RootElement.GetProperty("usage").GetProperty("cache_read_input_tokens").GetInt64());
        Assert.Equal(2, anthropic.RootElement.GetProperty("usage").GetProperty("output_tokens").GetInt64());
    }

    [Fact]
    public void SignedThinkingHistory_IsRejectedInsteadOfDropped()
    {
        const string request = """{"model":"claude","max_tokens":32,"messages":[{"role":"assistant","content":[{"type":"thinking","thinking":"plan","signature":"sig-secret"}]}]}""";
        Assert.Throws<ProtocolAdapterException>(() => AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(request, "public"));
    }

    [Fact]
    public void InvalidJsonAndUnsupportedResponseFormat_AreRejected()
    {
        Assert.Throws<ProtocolAdapterException>(() => AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages("{", "model"));
        Assert.Throws<ProtocolAdapterException>(() => AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages("""{"model":"x","messages":[],"response_format":{"type":"json_schema"}}""", "model"));
        Assert.Throws<ProtocolAdapterException>(() => AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(
            """{"model":"x","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png,base64;AA=="}}]}]}""", "model"));
    }

    private static JsonDocument Json(string value) => JsonDocument.Parse(value);
}
