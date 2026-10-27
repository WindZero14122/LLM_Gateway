using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ComputerUseProtocolTests
{
    private const string Image = "data:image/png;base64,AQID";

    [Fact]
    public void Race_response_with_unknown_cache_usage_does_not_fail_or_invent_a_measurement()
    {
        const string response = """{"id":"chat-screen","choices":[{"message":{"role":"assistant","content":"Observed screenshot"},"finish_reason":"stop"}],"usage":{"prompt_tokens":5,"completion_tokens":2,"total_tokens":7,"prompt_tokens_details":{"cached_tokens":null}}}""";
        using var converted = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(response, "pool"));
        var usage = converted.RootElement.GetProperty("usage");
        Assert.Equal(5, usage.GetProperty("input_tokens").GetInt32());
        Assert.False(usage.TryGetProperty("input_tokens_details", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Screenshot_observations_follow_all_parallel_tool_results(bool custom)
    {
        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(Request(custom), "gemini-test"));
        var messages = chat.RootElement.GetProperty("messages");
        Assert.Equal(new[] { "user", "assistant", "tool", "tool", "user", "assistant" },
            messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
        Assert.Equal(2, messages[1].GetProperty("tool_calls").GetArrayLength());
        Assert.Equal("call_screen", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("beforeafter", messages[2].GetProperty("content").GetString());
        Assert.Equal("call_text", messages[3].GetProperty("tool_call_id").GetString());
        var observation = messages[4].GetProperty("content");
        Assert.Contains("call_screen", observation[0].GetProperty("text").GetString());
        Assert.Equal("before", observation[1].GetProperty("text").GetString());
        Assert.Equal(Image, observation[2].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("high", observation[2].GetProperty("image_url").GetProperty("detail").GetString());
        Assert.Equal("after", observation[3].GetProperty("text").GetString());
        Assert.DoesNotContain(Image, messages[2].GetProperty("content").GetString());
    }

    [Fact]
    public void Screenshot_survives_anthropic_and_gemini_bridges()
    {
        var chat = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(Request(false), "gemini-test");
        using var anthropic = JsonDocument.Parse(AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(chat, "claude-test"));
        var content = anthropic.RootElement.GetProperty("messages").EnumerateArray()
            .SelectMany(message => message.GetProperty("content").EnumerateArray()).ToArray();
        Assert.Equal("AQID", Assert.Single(content, part => part.GetProperty("type").GetString() == "image")
            .GetProperty("source").GetProperty("data").GetString());
        Assert.Equal(2, content.Count(part => part.GetProperty("type").GetString() == "tool_result"));

        using var gemini = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(chat, "fixture-project"));
        var parts = gemini.RootElement.GetProperty("request").GetProperty("contents").EnumerateArray()
            .SelectMany(message => message.GetProperty("parts").EnumerateArray()).ToArray();
        Assert.Equal("AQID", Assert.Single(parts, part => part.TryGetProperty("inlineData", out _))
            .GetProperty("inlineData").GetProperty("data").GetString());
        Assert.Equal(2, parts.Count(part => part.TryGetProperty("functionResponse", out _)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Portable_replay_keeps_original_screenshot_and_converts_it_once(bool custom)
    {
        var store = new ResponsesConversationReplayStore();
        var request = Request(custom);
        var prepared = store.PreparePortableRequest(request, "source/model", "key", true, false);
        const string response = """{"id":"resp_screen","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""";
        Assert.True(store.TryStorePortableCompleted(prepared, response, false, "source/model", "key", true));
        var replay = store.PreparePortableRequest(
            """{"model":"target","previous_response_id":"resp_screen","input":"What changed?"}""",
            "target/model", "key", false, true);
        Assert.Contains("input_image", replay.UpstreamRequestJson);
        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(replay.UpstreamRequestJson, "target"));
        var images = chat.RootElement.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("content").ValueKind == JsonValueKind.Array)
            .SelectMany(message => message.GetProperty("content").EnumerateArray())
            .Where(part => part.GetProperty("type").GetString() == "image_url").ToArray();
        Assert.Single(images);
        Assert.Equal(Image, images[0].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("{\"type\":\"input_file\",\"file_id\":\"fixture\"}")]
    [InlineData("{\"type\":\"future_media\",\"text\":\"must not hide media\"}")]
    [InlineData("5")]
    public void Unsupported_tool_output_is_rejected_instead_of_silently_stripped(string part)
    {
        var request = JsonNode.Parse(Request(false))!;
        request["input"]![3]!["output"] = JsonNode.Parse("[" + part + "]");
        var error = Assert.Throws<ProtocolAdapterException>(() =>
            OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request.ToJsonString(), "target"));
        Assert.StartsWith("input.output", error.Parameter);
    }

    [Fact]
    public void Separate_image_message_remains_an_ordinary_image_message()
    {
        const string request = """{"model":"m","input":[{"role":"user","content":[{"type":"input_image","image_url":"data:image/png;base64,AQID"}]}]}""";
        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "target"));
        var message = Assert.Single(chat.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(Image, message.GetProperty("content")[0].GetProperty("image_url").GetProperty("url").GetString());
    }

    private static string Request(bool custom)
    {
        var callType = custom ? "custom_tool_call" : "function_call";
        var outputType = custom ? "custom_tool_call_output" : "function_call_output";
        var argument = custom ? "input" : "arguments";
        return $$"""
            {"model":"public","input":[
              {"role":"user","content":"Inspect the fixture"},
              {"type":"{{callType}}","call_id":"call_screen","namespace":"mcp__node_repl","name":"js","{{argument}}":"{}"},
              {"type":"{{callType}}","call_id":"call_text","namespace":"mcp__node_repl","name":"js","{{argument}}":"{}"},
              {"type":"{{outputType}}","call_id":"call_screen","output":[
                {"type":"input_text","text":"before"},
                {"type":"input_image","image_url":"data:image/png;base64,AQID","detail":"high"},
                {"type":"input_text","text":"after"}]},
              {"type":"{{outputType}}","call_id":"call_text","output":"metadata"},
              {"role":"assistant","content":"Observed the fixture"}
            ]}
            """;
    }
}
