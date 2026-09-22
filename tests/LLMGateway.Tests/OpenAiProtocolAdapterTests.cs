using System.Text.Json;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Tests;

public sealed class OpenAiProtocolAdapterTests
{
    [Fact]
    public void Chat_request_maps_messages_parameters_and_model()
    {
        const string request = """
            {
              "model": "public-model",
              "messages": [
                { "role": "system", "content": "You are concise." },
                { "role": "user", "content": "Hello" }
              ],
              "stream": false,
              "max_completion_tokens": 64,
              "temperature": 0.2,
              "reasoning_effort": "low"
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "gpt-oauth-model"));
        var root = document.RootElement;

        Assert.Equal("gpt-oauth-model", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Equal(64, root.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal("low", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal(2, root.GetProperty("input").GetArrayLength());
        Assert.Equal("input_text", root.GetProperty("input")[1].GetProperty("content")[0].GetProperty("type").GetString());
    }

    [Fact]
    public void Chat_request_maps_images_tools_and_tool_results()
    {
        const string request = """
            {
              "model": "public-model",
              "messages": [
                { "role": "user", "content": [
                  { "type": "text", "text": "Describe this." },
                  { "type": "image_url", "image_url": { "url": "data:image/png;base64,AA==", "detail": "high" } }
                ] },
                { "role": "assistant", "tool_calls": [
                  { "id": "call_1", "type": "function", "function": { "name": "lookup", "arguments": "{\"id\":1}" } }
                ] },
                { "role": "tool", "tool_call_id": "call_1", "content": "value" }
              ],
              "tools": [
                { "type": "function", "function": { "name": "lookup", "description": "Look up a value.", "parameters": { "type": "object" }, "strict": true } }
              ],
              "tool_choice": { "type": "function", "function": { "name": "lookup" } }
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "gpt-oauth-model"));
        var root = document.RootElement;
        var input = root.GetProperty("input");
        Assert.Equal("input_image", input[0].GetProperty("content")[1].GetProperty("type").GetString());
        Assert.Equal("call_1", input[1].GetProperty("call_id").GetString());
        Assert.Equal("function_call_output", input[2].GetProperty("type").GetString());
        Assert.Equal("lookup", root.GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.Equal("lookup", root.GetProperty("tool_choice").GetProperty("name").GetString());
    }

    [Fact]
    public void Responses_response_maps_text_function_call_and_usage()
    {
        const string response = """
            {
              "id": "resp_123",
              "created_at": 1700000000,
              "model": "gpt-oauth-model",
              "status": "completed",
              "output": [
                { "type": "message", "role": "assistant", "content": [ { "type": "output_text", "text": "Hello" } ] },
                { "type": "function_call", "call_id": "call_1", "name": "lookup", "arguments": "{\"id\":1}" }
              ],
              "usage": {
                "input_tokens": 10,
                "output_tokens": 4,
                "total_tokens": 14,
                "input_tokens_details": { "cached_tokens": 2 }
              }
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));
        var root = document.RootElement;
        var choice = root.GetProperty("choices")[0];

        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal("public-model", root.GetProperty("model").GetString());
        Assert.Equal("Hello", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        Assert.Equal("lookup", choice.GetProperty("message").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(10, root.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(2, root.GetProperty("usage").GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
    }

    [Fact]
    public void Unsupported_chat_parameter_has_stable_error_code_and_parameter()
    {
        const string request = "{\"model\":\"m\",\"messages\":[],\"n\":2}";

        var exception = Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "m"));

        Assert.Equal("unsupported_protocol_parameter", exception.Code);
        Assert.Equal("n", exception.Parameter);
    }
}
