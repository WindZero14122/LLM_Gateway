using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Tests;

public sealed class OpenAiProtocolAdapterTests
{
    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    public void Verbosity_without_format_is_mapped_independently(string verbosity)
    {
        using var result = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(JsonSerializer.Serialize(new { model = "m", input = "hi", text = new { verbosity } }), "upstream"));
        Assert.Equal(verbosity, result.RootElement.GetProperty("verbosity").GetString());
        Assert.False(result.RootElement.TryGetProperty("response_format", out _));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("3")]
    [InlineData("\"loud\"")]
    public void Invalid_verbosity_is_rejected(string verbosity)
    {
        Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions("{\"model\":\"m\",\"input\":\"hi\",\"text\":{\"verbosity\":" + verbosity + "}}", "upstream"));
    }

    [Fact]
    public void Empty_text_options_do_not_imply_a_response_format()
    {
        using var result = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions("""{"model":"m","input":"hi","text":{}}""", "upstream"));
        Assert.False(result.RootElement.TryGetProperty("response_format", out _));
    }

    [Fact]
    public void Large_standalone_text_request_matches_the_standard_chat_serialization()
    {
        var input = new string('a', 1024 * 1024) + "\"\\\r\n雪😀";
        var request = "{\"model\":\"public\",\"input\":" + JsonSerializer.Serialize(input) + ",\"stream\":true}";
        var expected = JsonSerializer.Serialize(new
        {
            model = "upstream",
            messages = new[] { new { role = "user", content = input } },
            stream = true
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var converted = OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream");

        Assert.Equal(expected, converted);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"summary\":\"auto\"}")]
    [InlineData("{\"summary\":\"detailed\"}")]
    public void Summary_only_reasoning_does_not_invent_an_effort(string reasoning)
    {
        using var result = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions("{\"model\":\"m\",\"input\":\"hi\",\"reasoning\":" + reasoning + "}", "upstream"));
        Assert.False(result.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("\"\"")]
    [InlineData("\" \"")]
    public void Explicit_invalid_reasoning_effort_is_rejected(string effort)
    {
        Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions("{\"model\":\"m\",\"input\":\"hi\",\"reasoning\":{\"effort\":" + effort + "}}", "upstream"));
    }

    [Fact]
    public void Explicit_effort_is_preserved_with_summary()
    {
        using var result = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions("""{"model":"m","input":"hi","reasoning":{"summary":"auto","effort":"high"}}""", "upstream"));
        Assert.Equal("high", result.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Theory]
    [InlineData("https://example.com/video.mp4")]
    [InlineData("data:video/mp4;base64,AAAA")]
    public void Video_url_round_trips_between_chat_and_responses(string url)
    {
        var request = JsonSerializer.Serialize(new
        {
            model = "public", messages = new[] { new { role = "user", content = new[] { new { type = "video_url", video_url = new { url } } } } }
        });
        var responses = OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "upstream");
        using var responseDocument = JsonDocument.Parse(responses);
        var responsePart = responseDocument.RootElement.GetProperty("input")[0].GetProperty("content")[0];
        Assert.Equal("input_video", responsePart.GetProperty("type").GetString());
        Assert.Equal(url, responsePart.GetProperty("video_url").GetString());
        using var chatDocument = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(responses, "upstream"));
        var chatPart = chatDocument.RootElement.GetProperty("messages")[0].GetProperty("content")[0];
        Assert.Equal("video_url", chatPart.GetProperty("type").GetString());
        Assert.Equal(url, chatPart.GetProperty("video_url").GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("{\"type\":\"input_video\",\"video_url\":\"https://example.com/v.mp4\",\"video_metadata\":{\"fps\":1}}")]
    [InlineData("{\"type\":\"input_video\",\"video_url\":{\"url\":\"https://example.com/v.mp4\"}}")]
    [InlineData("{\"type\":\"input_video\",\"video_url\":\"\"}")]
    public void Responses_video_rejects_unrepresentable_parameters(string part)
    {
        var request = "{\"model\":\"public\",\"input\":[{\"role\":\"user\",\"content\":[" + part + "]}]}";
        Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream"));
    }

    [Theory]
    [InlineData("user", "{\"url\":\"https://example.com/v.mp4\",\"fps\":1}")]
    [InlineData("user", "\"https://example.com/v.mp4\"")]
    [InlineData("assistant", "{\"url\":\"https://example.com/v.mp4\"}")]
    public void Chat_video_rejects_unrepresentable_parameters(string role, string video)
    {
        var request = "{\"model\":\"public\",\"messages\":[{\"role\":\"" + role + "\",\"content\":[{\"type\":\"video_url\",\"video_url\":" + video + "}]}]}";
        Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "upstream"));
    }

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
    public void Chat_request_preserves_explicit_store_value()
    {
        const string request = "{\"model\":\"public-model\",\"messages\":[],\"store\":true}";

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "gpt-oauth-model"));

        Assert.True(document.RootElement.GetProperty("store").GetBoolean());
    }

    [Fact]
    public void Chat_request_defaults_store_to_false_when_omitted()
    {
        const string request = "{\"model\":\"public-model\",\"messages\":[]}";

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "gpt-oauth-model"));

        Assert.False(document.RootElement.GetProperty("store").GetBoolean());
    }

    [Fact]
    public void Chat_request_maps_assistant_history_to_output_text_for_multi_turn_responses()
    {
        const string request = """
            {
              "model": "public-model",
              "messages": [
                { "role": "user", "content": "What are you?" },
                { "role": "assistant", "content": "I am an assistant." },
                { "role": "user", "content": "Answer again." }
              ]
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "gpt-oauth-model"));
        var input = document.RootElement.GetProperty("input");

        Assert.Equal("input_text", input[0].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("output_text", input[1].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("input_text", input[2].GetProperty("content")[0].GetProperty("type").GetString());
    }

    [Fact]
    public void Chat_request_preserves_assistant_refusal_as_responses_refusal()
    {
        const string request = """
            {
              "model": "public-model",
              "messages": [
                { "role": "assistant", "content": null, "refusal": "I cannot help with that." }
              ]
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "gpt-oauth-model"));
        var content = document.RootElement.GetProperty("input")[0].GetProperty("content")[0];

        Assert.Equal("refusal", content.GetProperty("type").GetString());
        Assert.Equal("I cannot help with that.", content.GetProperty("refusal").GetString());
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
                { "type": "function_call", "id": "fc_1", "call_id": "call_1", "name": "lookup", "arguments": "{\"id\":1}" }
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
        Assert.Equal("call_1", choice.GetProperty("message").GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("lookup", choice.GetProperty("message").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(10, root.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(2, root.GetProperty("usage").GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
    }

    [Fact]
    public void Responses_response_with_null_error_maps_text_and_usage()
    {
        const string response = """
            {
              "id": "resp_null_error_text",
              "status": "completed",
              "error": null,
              "output": [
                { "type": "message", "role": "assistant", "content": [ { "type": "output_text", "text": "Hello" } ] }
              ],
              "usage": { "input_tokens": 3, "output_tokens": 2, "total_tokens": 5 }
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));
        var root = document.RootElement;

        Assert.Equal("Hello", root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(3, root.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(2, root.GetProperty("usage").GetProperty("completion_tokens").GetInt32());
        Assert.Equal(5, root.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public void Responses_response_with_null_error_maps_function_call()
    {
        const string response = """
            {
              "id": "resp_null_error_tool",
              "status": "completed",
              "error": null,
              "output": [
                { "type": "function_call", "id": "fc_1", "call_id": "call_1", "name": "lookup", "arguments": "{\"id\":1}" }
              ]
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));
        var choice = document.RootElement.GetProperty("choices")[0];
        var call = choice.GetProperty("message").GetProperty("tool_calls")[0];

        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        Assert.Equal("call_1", call.GetProperty("id").GetString());
        Assert.Equal("lookup", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"id\":1}", call.GetProperty("function").GetProperty("arguments").GetString());
    }

    [Fact]
    public void Responses_non_null_error_envelope_is_preserved_verbatim()
    {
        const string response = """
            {"error":{"message":"request failed","type":"server_error","code":"upstream_failure"}}
            """;

        Assert.Equal(response, OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));
    }

    [Fact]
    public void Responses_function_call_falls_back_to_id_when_call_id_is_missing()
    {
        const string response = """
            {
              "id": "resp_123",
              "output": [
                { "type": "function_call", "call_id": "", "id": "fc_123", "name": "lookup", "arguments": "{}" }
              ]
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));
        var toolCall = document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("tool_calls")[0];

        Assert.Equal("fc_123", toolCall.GetProperty("id").GetString());
        Assert.Equal("lookup", toolCall.GetProperty("function").GetProperty("name").GetString());
    }

    [Fact]
    public void Responses_function_call_rejects_missing_name_with_stable_error()
    {
        const string response = """
            {
              "output": [
                { "type": "function_call", "call_id": "call_123", "name": "", "arguments": "{}" }
              ]
            }
            """;

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));

        Assert.Equal("invalid_protocol_parameter", exception.Code);
        Assert.Equal("output.name", exception.Parameter);
        Assert.Contains("non-empty name", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Responses_function_call_rejects_missing_call_id_and_id_with_stable_error()
    {
        const string response = """
            {
              "output": [
                { "type": "function_call", "name": "lookup", "arguments": "{}" }
              ]
            }
            """;

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));

        Assert.Equal("invalid_protocol_parameter", exception.Code);
        Assert.Equal("output.call_id", exception.Parameter);
        Assert.Contains("non-empty call_id or id", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Responses_function_call_rejects_whitespace_name_and_ids()
    {
        const string response = """
            {
              "output": [
                { "type": "function_call", "call_id": "  ", "id": " ", "name": "  ", "arguments": "{}" }
              ]
            }
            """;

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));

        Assert.Equal("invalid_protocol_parameter", exception.Code);
        Assert.Equal("output.call_id", exception.Parameter);
    }

    [Fact]
    public void Unsupported_chat_parameter_has_stable_error_code_and_parameter()
    {
        const string request = "{\"model\":\"m\",\"messages\":[],\"n\":2}";

        var exception = Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ChatCompletionsToResponses(request, "m"));

        Assert.Equal("unsupported_protocol_parameter", exception.Code);
        Assert.Equal("n", exception.Parameter);
    }

    [Fact]
    public void Responses_request_maps_instructions_input_tools_and_tool_output()
    {
        const string request = """
            {
              "model":"public-model",
              "instructions":"Be concise.",
              "input":[
                {"role":"user","content":[{"type":"input_text","text":"Describe"},{"type":"input_image","image_url":"data:image/png;base64,AA==","detail":"high"}]},
                {"type":"function_call_output","call_id":"call_1","output":"value"}
              ],
              "max_output_tokens":32,
              "tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}}],
              "tool_choice":{"type":"function","name":"lookup"}
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream-model"));
        var root = document.RootElement;
        Assert.Equal("upstream-model", root.GetProperty("model").GetString());
        Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("image_url", root.GetProperty("messages")[1].GetProperty("content")[1].GetProperty("type").GetString());
        Assert.Equal("tool", root.GetProperty("messages")[2].GetProperty("role").GetString());
        Assert.Equal(32, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("lookup", root.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("lookup", root.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());
    }

    [Fact]
    public void Responses_request_maps_json_schema_text_format_to_chat_response_format()
    {
        const string request = """
            {
              "model":"public-model",
              "input":"Return the object.",
              "text":{
                "format":{
                  "type":"json_schema",
                  "name":"result",
                  "schema":{"type":"object","properties":{"ok":{"type":"boolean"}}},
                  "strict":true
                }
              }
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream-model"));
        var format = document.RootElement.GetProperty("response_format");

        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var schema = format.GetProperty("json_schema");
        Assert.Equal("result", schema.GetProperty("name").GetString());
        Assert.Equal("object", schema.GetProperty("schema").GetProperty("type").GetString());
        Assert.True(schema.GetProperty("strict").GetBoolean());
    }

    [Fact]
    public void Chat_response_maps_message_tool_call_and_usage_to_responses()
    {
        const string response = """
            {
              "id":"chatcmpl_1","created":1700000000,"model":"upstream-model",
              "choices":[{"index":0,"message":{"role":"assistant","content":"hello","tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{\"id\":1}"}}]},"finish_reason":"tool_calls"}],
              "usage":{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14}
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(response, "public-model"));
        var root = document.RootElement;
        Assert.Equal("response", root.GetProperty("object").GetString());
        Assert.Equal("public-model", root.GetProperty("model").GetString());
        Assert.Equal("completed", root.GetProperty("status").GetString());
        var message = Assert.Single(root.GetProperty("output").EnumerateArray(), item => item.GetProperty("type").GetString() == "message");
        var functionCall = Assert.Single(root.GetProperty("output").EnumerateArray(), item => item.GetProperty("type").GetString() == "function_call");
        Assert.Equal("output_text", message.GetProperty("content")[0].GetProperty("type").GetString());
        Assert.StartsWith("msg_", message.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("lookup", functionCall.GetProperty("name").GetString());
        Assert.Equal(14, root.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public void Non_streaming_chat_message_uses_msg_prefix_and_keeps_reasoning_id_unchanged()
    {
        const string response = """
            {"id":"resp-upstream","choices":[{"message":{"role":"assistant","content":"hello","reasoning_content":"thinking"},"finish_reason":"stop"}]}
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(response, "public-model"));
        var root = document.RootElement;
        var message = Assert.Single(root.GetProperty("output").EnumerateArray(), item => item.GetProperty("type").GetString() == "message");
        var reasoning = Assert.Single(root.GetProperty("output").EnumerateArray(), item => item.GetProperty("type").GetString() == "reasoning");

        Assert.Equal("resp-upstream", root.GetProperty("id").GetString());
        Assert.StartsWith("msg_", message.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("resp-upstream-msg-reasoning", reasoning.GetProperty("id").GetString());
    }

    [Fact]
    public void Chat_function_call_thought_signature_round_trips_through_responses_input()
    {
        const string response = """
            {
              "id":"chatcmpl_signed",
              "choices":[{"index":0,"message":{"role":"assistant","tool_calls":[{
                "id":"call_signed",
                "type":"function",
                "extra_content":{"google":{"thought_signature":"AQIDBA=="},"vendor":{"drop":"me"}},
                "function":{"name":"glob","arguments":"{\"pattern\":\"*.cs\"}"}
              }]},"finish_reason":"tool_calls"}]
            }
            """;

        using var convertedResponse = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(response, "public-model"));
        var functionCall = Assert.Single(convertedResponse.RootElement.GetProperty("output").EnumerateArray(),
            item => item.GetProperty("type").GetString() == "function_call");
        Assert.Equal("AQIDBA==", functionCall.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
        Assert.False(functionCall.GetProperty("extra_content").TryGetProperty("vendor", out _));

        const string followUp = """
            {"model":"public-model","input":[
              {"type":"function_call","call_id":"call_signed","name":"glob","arguments":"{\"pattern\":\"*.cs\"}","extra_content":{"google":{"thought_signature":"AQIDBA=="}}},
              {"type":"function_call_output","call_id":"call_signed","output":"Program.cs"}
            ]}
            """;
        using var convertedRequest = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(followUp, "upstream"));
        var replay = convertedRequest.RootElement.GetProperty("messages")[0].GetProperty("tool_calls")[0];
        Assert.Equal("AQIDBA==", replay.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
    }

    [Fact]
    public void Responses_function_call_thought_signature_round_trips_to_chat_output()
    {
        const string response = """
            {"id":"resp_signed","output":[
              {"type":"function_call","id":"fc_1","call_id":"call_signed","name":"glob","arguments":"{}","extra_content":{"google":{"thought_signature":"AQIDBA=="}}}
            ],"status":"completed"}
            """;

        using var converted = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesToChatCompletions(response, "public-model"));
        var call = converted.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("tool_calls")[0];
        Assert.Equal("AQIDBA==", call.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
    }

    [Fact]
    public void Chat_response_with_null_error_maps_text_and_usage_to_responses()
    {
        const string response = """
            {
              "id":"chatcmpl_null_error","model":"upstream-model","error":null,
              "choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
              "usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(response, "public-model"));
        var root = document.RootElement;
        var message = Assert.Single(root.GetProperty("output").EnumerateArray());

        Assert.Equal("message", message.GetProperty("type").GetString());
        Assert.Equal("hello", message.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(3, root.GetProperty("usage").GetProperty("input_tokens").GetInt32());
        Assert.Equal(2, root.GetProperty("usage").GetProperty("output_tokens").GetInt32());
        Assert.Equal(5, root.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public void Responses_request_keeps_codex_function_and_namespace_tools_but_omits_hosted_tools()
    {
        // Shape captured from Codex CLI 0.156.1 talking to a Gateway Responses
        // provider: four function tools, one namespace group, and one hosted
        // web_search declaration.
        const string request = """
            {
              "model":"DeepSeek/DeepSeek-V4.1-Flash",
              "input":[{"role":"user","content":[{"type":"input_text","text":"hi"}]}],
              "tools":[
                {"type":"function","name":"exec_command","parameters":{"type":"object","properties":{"cmd":{"type":"string"}}}},
                {"type":"namespace","name":"multi_agent_v1","tools":[{"type":"function","name":"spawn_agent","parameters":{"type":"object"}}]},
                {"type":"web_search","external_web_access":false}
              ],
              "tool_choice":"auto",
              "include":["reasoning.encrypted_content"],
              "prompt_cache_key":"cache-key-1",
              "client_metadata":{"origin":"codex-cli"}
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "DeepSeek-V4.1-Flash"));
        var root = document.RootElement;
        var tools = root.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(2, tools.Length);
        Assert.Equal("exec_command", tools[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("gateway_tool_1", tools[1].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("cache-key-1", root.GetProperty("prompt_cache_key").GetString());
        Assert.False(root.TryGetProperty("include", out _));
        Assert.False(root.TryGetProperty("client_metadata", out _));
    }

    [Fact]
    public void Namespaced_function_call_round_trips_through_chat_and_replays_into_next_turn()
    {
        const string request = """
            {"model":"m","input":"Find files","tools":[
              {"type":"namespace","name":"functions","tools":[{"type":"function","name":"exec_command","parameters":{"type":"object"}}]},
              {"type":"namespace","name":"multi_agent_v1","tools":[{"type":"function","name":"spawn_agent","parameters":{"type":"object"}}]}
            ]}
            """;
        using var converted = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream", out var names));
        var tools = converted.RootElement.GetProperty("tools");
        Assert.Equal(2, tools.GetArrayLength());
        Assert.Equal("gateway_tool_0", tools[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("gateway_tool_1", tools[1].GetProperty("function").GetProperty("name").GetString());

        const string upstream = """
            {"id":"chat_1","choices":[{"message":{"role":"assistant","tool_calls":[
              {"id":"call_1","type":"function","function":{"name":"gateway_tool_1","arguments":"{}"}}
            ]},"finish_reason":"tool_calls"}]}
            """;
        using var response = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(upstream, "m", names));
        var call = Assert.Single(response.RootElement.GetProperty("output").EnumerateArray());
        Assert.Equal("multi_agent_v1", call.GetProperty("namespace").GetString());
        Assert.Equal("spawn_agent", call.GetProperty("name").GetString());

        const string followUp = """
            {"model":"m","input":[{"type":"function_call","namespace":"multi_agent_v1","name":"spawn_agent","call_id":"call_1","arguments":"{}"},
              {"type":"function_call_output","call_id":"call_1","output":"done"}],
             "tools":[{"type":"namespace","name":"multi_agent_v1","tools":[{"type":"function","name":"spawn_agent","parameters":{"type":"object"}}]}]}
            """;
        using var replay = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(followUp, "upstream"));
        var messages = replay.RootElement.GetProperty("messages");
        Assert.Equal("gateway_tool_0", messages[0].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("tool", messages[1].GetProperty("role").GetString());
    }

    [Fact]
    public void Chat_shaped_function_declaration_has_a_name_and_does_not_fail_before_upstream_call()
    {
        const string request = """
            {"model":"m","input":"hi","tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """;
        using var converted = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream"));
        Assert.Equal("lookup", converted.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
    }

    [Fact]
    public void Custom_tool_round_trips_freeform_input_without_executing_it_in_gateway()
    {
        const string request = """
            {"model":"m","input":"run","tools":[{"type":"namespace","name":"functions","tools":[{"type":"custom","name":"exec","description":"Run JavaScript"}]}]}
            """;
        using var converted = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream", out var names));
        Assert.Equal("gateway_tool_0", converted.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        const string upstream = """
            {"choices":[{"message":{"role":"assistant","tool_calls":[{"id":"call_1","type":"function","function":{"name":"gateway_tool_0","arguments":"{\"input\":\"text(1)\"}"}}]},"finish_reason":"tool_calls"}]}
            """;
        using var response = JsonDocument.Parse(OpenAiProtocolAdapter.ChatCompletionsResponseToResponses(upstream, "m", names));
        var call = Assert.Single(response.RootElement.GetProperty("output").EnumerateArray());
        Assert.Equal("custom_tool_call", call.GetProperty("type").GetString());
        Assert.Equal("functions", call.GetProperty("namespace").GetString());
        Assert.Equal("exec", call.GetProperty("name").GetString());
        Assert.Equal("text(1)", call.GetProperty("input").GetString());
    }

    [Fact]
    public void Parallel_responses_tool_calls_replay_as_one_chat_assistant_message()
    {
        const string request = """
            {"model":"m","input":[
              {"type":"function_call","call_id":"call_1","name":"one","arguments":"{}"},
              {"type":"function_call","call_id":"call_2","name":"two","arguments":"{}"},
              {"type":"function_call_output","call_id":"call_1","output":"1"},
              {"type":"function_call_output","call_id":"call_2","output":"2"}
            ]}
            """;
        using var converted = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "upstream"));
        var messages = converted.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.Equal(2, messages[0].GetProperty("tool_calls").GetArrayLength());
        Assert.Equal("tool", messages[1].GetProperty("role").GetString());
        Assert.Equal("tool", messages[2].GetProperty("role").GetString());
    }

    [Fact]
    public void Responses_request_still_rejects_include_entries_that_carry_content()
    {
        const string request = """
            {
              "model":"m",
              "input":"hi",
              "include":["message.output_text.logprobs","reasoning.encrypted_content","unexpected.entry"]
            }
            """;

        var exception = Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.Equal("unsupported_protocol_parameter", exception.Code);
        Assert.Equal("include", exception.Parameter);
    }

    [Fact]
    public void Responses_request_maps_the_usage_stream_hint_codex_sends()
    {
        // The Codex desktop client adds stream_options to its Responses body;
        // treating it as unmappable rejected every third-party request with 422.
        const string request = """
            {
              "model":"m",
              "input":"hi",
              "stream":true,
              "stream_options":{"include_usage":true}
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));
        var root = document.RootElement;
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public void Responses_request_omits_the_usage_stream_hint_when_it_is_disabled()
    {
        const string request = """
            {"model":"m","input":"hi","stream":true,"stream_options":{"include_usage":false}}
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("stream_options", out _));
    }

    [Fact]
    public void Responses_request_ignores_unknown_keys_inside_stream_options()
    {
        const string request = """
            {"model":"m","input":"hi","stream":true,"stream_options":{"include_usage":true,"future_hint":7}}
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));
        var root = document.RootElement;
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(root.GetProperty("stream_options").TryGetProperty("future_hint", out _));
    }

    [Fact]
    public void Responses_request_rejects_a_non_boolean_usage_stream_hint()
    {
        const string request = """
            {"model":"m","input":"hi","stream_options":{"include_usage":"yes"}}
            """;

        var exception = Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.Equal("stream_options.include_usage", exception.Parameter);
    }

    [Fact]
    public void Responses_request_drops_provider_opaque_replay_state_from_a_resumed_codex_session()
    {
        // Encrypted reasoning and references are opaque. A completed custom
        // tool call is replayable as a Chat function call and its tool result.
        const string request = """
            {
              "model":"m",
              "input":[
                {"type":"compaction","id":"cmp_1","encrypted_content":"lgw1:VGVzdA=="},
                {"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"gAAAAABopaque"},
                {"type":"item_reference","id":"ref_1"},
                {"type":"tool_search_call","call_id":"search_1","arguments":{"query":"mcp"}},
                {"type":"tool_search_output","call_id":"search_1","tools":[]},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"continue"}]},
                {"type":"custom_tool_call","call_id":"call_1","name":"exec","input":"const r = await tools.exec_command({cmd:\"ls\"});"},
                {"type":"custom_tool_call_output","call_id":"call_1","output":[{"type":"input_text","text":"file.txt"}]},
                {"type":"local_shell_call","call_id":"call_2","action":{"type":"exec","command":["ls"]}},
                {"type":"web_search_call","id":"ws_1","status":"completed"},
                {"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}
              ]
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));
        var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();

        Assert.Equal(5, messages.Length);
        Assert.StartsWith(CodexCompactionText.SummaryPrefix, messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("Test", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
        Assert.Equal("tool", messages[3].GetProperty("role").GetString());
        Assert.Equal("assistant", messages[4].GetProperty("role").GetString());
    }

    [Fact]
    public void Rejects_opaque_compaction_when_converting_responses_to_chat()
    {
        const string request = """{"model":"m","input":[{"type":"compaction","encrypted_content":"gAAAAABopaque"}]}""";

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.Equal("opaque_compaction_not_portable", exception.Code);
        Assert.Contains("Restart the conversation", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Responses_request_replays_a_code_mode_result_together_with_its_call()
    {
        // A custom-tool program is only passed back to Codex for execution;
        // when replaying history, the Chat upstream receives it as an ordinary
        // assistant function call followed by its result.
        const string request = """
            {
              "model":"m",
              "input":[
                {"type":"message","role":"user","content":[{"type":"input_text","text":"list files"}]},
                {"type":"custom_tool_call","call_id":"call_pair","name":"exec","input":"const r = await tools.exec_command({cmd:\"ls\"});"},
                {"type":"custom_tool_call_output","call_id":"call_pair","output":[{"type":"input_text","text":"file.txt"}]},
                {"type":"message","role":"assistant","content":[{"type":"output_text","text":"there is one file"}]}
              ]
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));
        var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();

        Assert.Equal(4, messages.Length);
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        Assert.Equal("gateway_tool_0", messages[1].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("tool", messages[2].GetProperty("role").GetString());
        Assert.Equal("assistant", messages[3].GetProperty("role").GetString());
    }

    [Fact]
    public void Responses_request_rejects_a_replayed_tool_call_that_has_no_result()
    {
        const string request = """
            {"model":"m","input":[{"type":"function_call","call_id":"call_orphan","name":"exec_command","arguments":"{}"}]}
            """;

        var exception = Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.Equal("input", exception.Parameter);
    }

    [Fact]
    public void Responses_request_rejects_an_unknown_tool_type_instead_of_dropping_it()
    {
        const string request = """
            {"model":"m","input":"hi","tools":[{"type":"totally_new_tool"}]}
            """;

        var exception = Assert.Throws<ProtocolAdapterException>(() => OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.Equal("unsupported_protocol_parameter", exception.Code);
        Assert.Equal("tools.type", exception.Parameter);
    }

    [Fact]
    public void Responses_request_maps_the_developer_role_to_system_for_a_chat_upstream()
    {
        // Codex records replayed instruction items with the Responses
        // "developer" role, which third-party Chat Completions upstreams reject
        // with "developer is not one of ['system', 'assistant', 'user', ...]".
        const string request = """
            {
              "model":"m",
              "input":[
                {"type":"message","role":"developer","content":[{"type":"input_text","text":"Be concise."}]},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"hi"}]}
              ]
            }
            """;

        using var document = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));
        var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("Be concise.", messages[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
    }
}
