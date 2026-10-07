using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Antigravity;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Tests;

public sealed class AntigravityProtocolAdapterTests
{
    [Fact]
    public void Chat_request_maps_roles_text_image_and_generation_without_transport_stream_field()
    {
        const string input = """
            {
              "model":"google/antigravity-model",
              "stream":true,
              "messages":[
                {"role":"system","content":"System rule"},
                {"role":"developer","content":"Developer rule"},
                {"role":"user","content":[
                  {"type":"text","text":"What is in this image?"},
                  {"type":"image_url","image_url":{"url":"data:image/png;base64,iVBORw0KGgo="}}
                ]},
                {"role":"assistant","content":"A cat."}
              ],
              "temperature":0.25,
              "top_p":0.8,
              "max_tokens":120,
              "stop":["END"]
            }
            """;

        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "cloud-project", "request-123"));
        var root = document.RootElement;
        Assert.Equal("google/antigravity-model", root.GetProperty("model").GetString());
        Assert.Equal("antigravity", root.GetProperty("userAgent").GetString());
        Assert.Equal("request-123", root.GetProperty("requestId").GetString());
        Assert.Equal("agent", root.GetProperty("requestType").GetString());
        Assert.Equal("cloud-project", root.GetProperty("project").GetString());
        Assert.False(root.TryGetProperty("stream", out _));

        var request = root.GetProperty("request");
        Assert.StartsWith("-", request.GetProperty("sessionId").GetString());
        Assert.Equal("user", request.GetProperty("systemInstruction").GetProperty("role").GetString());
        Assert.Equal("System rule", request.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("Developer rule", request.GetProperty("systemInstruction").GetProperty("parts")[1].GetProperty("text").GetString());
        Assert.Equal("user", request.GetProperty("contents")[0].GetProperty("role").GetString());
        Assert.Equal("What is in this image?", request.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("image/png", request.GetProperty("contents")[0].GetProperty("parts")[1].GetProperty("inlineData").GetProperty("mimeType").GetString());
        Assert.Equal("model", request.GetProperty("contents")[1].GetProperty("role").GetString());
        Assert.Equal(0.25, request.GetProperty("generationConfig").GetProperty("temperature").GetDouble());
        Assert.Equal(0.8, request.GetProperty("generationConfig").GetProperty("topP").GetDouble());
        Assert.Equal(120, request.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("END", request.GetProperty("generationConfig").GetProperty("stopSequences")[0].GetString());
    }

    [Fact]
    public void Claude_request_uses_validated_function_mode()
    {
        const string input = """
            {"model":"claude-sonnet-4-6","messages":[{"role":"user","content":"hello"}],"tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],"tool_choice":"required"}
            """;
        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "project"));
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("stream", out _));
        Assert.Equal("VALIDATED", root.GetProperty("request").GetProperty("toolConfig")
            .GetProperty("functionCallingConfig").GetProperty("mode").GetString());
    }

    [Fact]
    public void Chat_tool_choice_is_translated_to_antigravity_function_calling_config()
    {
        const string input = """
            {
              "model":"m",
              "messages":[{"role":"user","content":"run it"}],
              "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],
              "tool_choice":{"type":"function","function":{"name":"lookup"}}
            }
            """;

        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "project"));
        var config = document.RootElement.GetProperty("request").GetProperty("toolConfig").GetProperty("functionCallingConfig");
        Assert.Equal("ANY", config.GetProperty("mode").GetString());
        Assert.Equal("lookup", config.GetProperty("allowedFunctionNames")[0].GetString());
    }

    [Fact]
    public void Chat_tools_map_declarations_calls_and_tool_results_without_renaming()
    {
        const string input = """
            {
              "model":"m",
              "messages":[
                {"role":"user","content":"Find a file"},
                {"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"name":"multi_agent_v1.spawn_agent","arguments":"{\"task\":\"search\"}"}}]},
                {"role":"tool","tool_call_id":"call-1","content":"done"}
              ],
              "tools":[{"type":"function","function":{"name":"multi_agent_v1.spawn_agent","description":"Start a worker","parameters":{"type":"object","properties":{"task":{"type":"string"}}}}}]
            }
            """;

        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "project"));
        var request = document.RootElement.GetProperty("request");
        var contents = request.GetProperty("contents");
        var call = contents[1].GetProperty("parts")[0].GetProperty("functionCall");
        Assert.Equal("multi_agent_v1.spawn_agent", call.GetProperty("name").GetString());
        Assert.Equal("search", call.GetProperty("args").GetProperty("task").GetString());
        var functionResponse = contents[2].GetProperty("parts")[0].GetProperty("functionResponse");
        Assert.Equal("multi_agent_v1.spawn_agent", functionResponse.GetProperty("name").GetString());
        Assert.Equal("done", functionResponse.GetProperty("response").GetProperty("content").GetString());
        var declaration = request.GetProperty("tools")[0].GetProperty("functionDeclarations")[0];
        Assert.Equal("multi_agent_v1.spawn_agent", declaration.GetProperty("name").GetString());
        Assert.Equal("Start a worker", declaration.GetProperty("description").GetString());
        Assert.Equal("object", declaration.GetProperty("parameters").GetProperty("type").GetString());
    }

    [Fact]
    public void Chat_tool_call_replays_thought_signature_as_a_part_field()
    {
        const string input = """
            {
              "model":"gemini-3-pro",
              "messages":[
                {"role":"user","content":"Find a file"},
                {"role":"assistant","tool_calls":[{
                  "id":"call_signed",
                  "type":"function",
                  "extra_content":{"google":{"thought_signature":"AQIDBA=="}},
                  "function":{"name":"glob","arguments":"{\"pattern\":\"*.cs\"}"}
                }]}
              ]
            }
            """;

        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "project"));
        var part = document.RootElement.GetProperty("request").GetProperty("contents")[1].GetProperty("parts")[0];

        Assert.Equal("glob", part.GetProperty("functionCall").GetProperty("name").GetString());
        Assert.Equal("call_signed", part.GetProperty("functionCall").GetProperty("id").GetString());
        Assert.Equal("AQIDBA==", part.GetProperty("thoughtSignature").GetString());
    }

    [Theory]
    [InlineData("gemini-3-pro", "parametersJsonSchema")]
    [InlineData("MODELS/GEMINI-3-PRO", "parametersJsonSchema")]
    [InlineData("claude-sonnet-4-6", "parameters")]
    [InlineData("gpt-5", "parameters")]
    [InlineData("unknown-model", "parameters")]
    public void Chat_tool_parameters_use_the_schema_field_for_the_upstream_model(string model, string expectedField)
    {
        const string schema = """
            {"$defs":{"Value":{"type":["string","null"]}},"type":"object","properties":{"choice":{"oneOf":[{"$ref":"#/$defs/Value"},{"type":"array","items":{"type":"object","properties":{"enabled":{"enum":[true,false]}}}}]}},"required":["choice"],"additionalProperties":false}
            """;
        var input = BuildToolRequest(model, schema);

        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "project"));
        var declaration = document.RootElement.GetProperty("request").GetProperty("tools")[0].GetProperty("functionDeclarations")[0];

        Assert.True(declaration.TryGetProperty(expectedField, out var actualSchema));
        var unexpectedField = expectedField == "parameters" ? "parametersJsonSchema" : "parameters";
        Assert.False(declaration.TryGetProperty(unexpectedField, out _));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(schema), JsonNode.Parse(actualSchema.GetRawText())));
    }

    [Fact]
    public void Gemini_tools_preserve_complex_schemas_and_order_beyond_two_hundred_declarations()
    {
        const string schema = """
            {
              "$defs": {"Value": {"type": ["string", "null"]}},
              "type": "object",
              "properties": {
                "choice": {
                  "anyOf": [
                    {"$ref": "#/$defs/Value"},
                    {"type": "array", "items": {"type": "object", "properties": {"enabled": {"enum": [true]}}}}
                  ]
                }
              }
            }
            """;
        var tools = new JsonArray();
        for (var index = 0; index < 220; index++)
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = $"tool_{index}",
                    ["parameters"] = JsonNode.Parse(schema)
                }
            });
        }
        var input = new JsonObject
        {
            ["model"] = "gemini-3-pro",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello" }),
            ["tools"] = tools
        }.ToJsonString();

        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "project"));
        var declarations = document.RootElement.GetProperty("request").GetProperty("tools")[0].GetProperty("functionDeclarations");

        Assert.Equal(220, declarations.GetArrayLength());
        for (var index = 0; index < declarations.GetArrayLength(); index++)
        {
            var declaration = declarations[index];
            Assert.Equal($"tool_{index}", declaration.GetProperty("name").GetString());
            Assert.False(declaration.TryGetProperty("parameters", out _));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(schema), JsonNode.Parse(declaration.GetProperty("parametersJsonSchema").GetRawText())));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("\"schema\"")]
    public void Gemini_tool_parameters_must_be_a_schema_object(string schema)
    {
        var exception = Assert.Throws<AntigravityProtocolException>(() =>
            AntigravityRequestAdapter.ChatCompletionsToAntigravity(BuildToolRequest("gemini-3-pro", schema), "project"));

        Assert.Equal("invalid_request_error", exception.Code);
        Assert.Equal("tools[0].function.parameters", exception.Parameter);
        Assert.Contains("index 0", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(schema, exception.Message, StringComparison.Ordinal);
    }

    private static string BuildToolRequest(string model, string schema)
        => new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello" }),
            ["tools"] = new JsonArray(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "inspect_schema",
                    ["description"] = "schema probe",
                    ["parameters"] = JsonNode.Parse(schema)
                }
            })
        }.ToJsonString();

    [Fact]
    public void Antigravity_non_stream_response_maps_text_tools_usage_and_finish_reason()
    {
        const string input = """
            {
              "responseId":"resp-1",
              "candidates":[{"content":{"role":"model","parts":[
                {"text":"Searching."},
                {"functionCall":{"name":"lookup","args":{"id":7}}}
              ]},"finishReason":"STOP"}],
              "usageMetadata":{"promptTokenCount":11,"candidatesTokenCount":5,"thoughtsTokenCount":3,"totalTokenCount":19}
            }
            """;

        using var document = JsonDocument.Parse(AntigravityResponseAdapter.AntigravityResponseToChatCompletions(input, "public-model"));
        var root = document.RootElement;
        Assert.Equal("chat.completion", root.GetProperty("object").GetString());
        Assert.Equal("public-model", root.GetProperty("model").GetString());
        var choice = root.GetProperty("choices")[0];
        Assert.Equal("Searching.", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        var tool = choice.GetProperty("message").GetProperty("tool_calls")[0];
        Assert.Equal("lookup", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"id\":7}", tool.GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal(19, root.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        Assert.Equal(8, root.GetProperty("usage").GetProperty("completion_tokens").GetInt32());
        Assert.Equal(3, root.GetProperty("usage").GetProperty("completion_tokens_details").GetProperty("reasoning_tokens").GetInt32());
    }

    [Fact]
    public void Antigravity_non_stream_response_preserves_function_call_thought_signature()
    {
        const string input = """
            {
              "candidates":[{"content":{"role":"model","parts":[
                {"functionCall":{"id":"call_1","name":"glob","args":{"pattern":"*.cs"}},"thoughtSignature":"AQIDBA=="}
              ]},"finishReason":"STOP"}]
            }
            """;

        using var document = JsonDocument.Parse(AntigravityResponseAdapter.AntigravityResponseToChatCompletions(input, "gemini-3-pro"));
        var tool = document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("tool_calls")[0];

        Assert.Equal("AQIDBA==", tool.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
    }

    [Fact]
    public void Antigravity_stream_events_map_text_tool_calls_and_finish_reason()
    {
        const string textEvent = """
            {"responseId":"resp-stream","candidates":[{"content":{"parts":[{"text":"Hello"}]}}]}
            """;
        using var textChunk = JsonDocument.Parse(AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(textEvent, "m", "chat-stream"));
        Assert.Equal("chat.completion.chunk", textChunk.RootElement.GetProperty("object").GetString());
        Assert.Equal("Hello", textChunk.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString());

        const string toolEvent = """
            {"response":{"candidates":[{"content":{"parts":[{"functionCall":{"name":"run_task","args":{"cmd":"go"}}}]},"finishReason":"STOP"}]}}
            """;
        using var toolChunk = JsonDocument.Parse(AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(toolEvent, "m", "chat-stream"));
        var choice = toolChunk.RootElement.GetProperty("choices")[0];
        Assert.Equal("tool_calls", choice.GetProperty("finish_reason").GetString());
        Assert.Equal("run_task", choice.GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("[DONE]", AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk("[DONE]", "m"));
    }

    [Fact]
    public void Antigravity_stream_tool_frames_without_finish_reason_do_not_synthesize_terminal_chunks()
    {
        const string first = """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"first","args":{}}}]}}]}""";
        const string second = """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"second","args":{}}}]}}]}""";

        using var firstChunk = JsonDocument.Parse(AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(first, "m", "stream", 0));
        using var secondChunk = JsonDocument.Parse(AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(second, "m", "stream", 1));

        Assert.True(firstChunk.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").ValueKind is JsonValueKind.Null);
        Assert.True(secondChunk.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").ValueKind is JsonValueKind.Null);
        Assert.Equal(0, firstChunk.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("index").GetInt32());
        Assert.Equal(1, secondChunk.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("index").GetInt32());
    }

    [Fact]
    public void Antigravity_sse_top_level_error_throws_protocol_exception()
    {
        var exception = Assert.Throws<AntigravityProtocolException>(() =>
            AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(
                """{"error":{"status":"UNAVAILABLE","message":"private"}}""", "m"));

        Assert.Equal("invalid_protocol_payload", exception.Code);
        Assert.DoesNotContain("private", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Antigravity_stream_event_preserves_function_call_thought_signature()
    {
        const string toolEvent = """
            {"candidates":[{"content":{"parts":[
              {"functionCall":{"id":"call_stream","name":"glob","args":{"pattern":"*.cs"}},"thoughtSignature":"AQIDBA=="}
            ]},"finishReason":"STOP"}]}
            """;

        using var document = JsonDocument.Parse(AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(toolEvent, "gemini-3-pro"));
        var tool = document.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0];

        Assert.Equal("AQIDBA==", tool.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
    }

    [Fact]
    public void Antigravity_stream_tool_call_offsets_keep_separate_calls_distinct()
    {
        const string firstEvent = """
            {"candidates":[{"content":{"parts":[{"functionCall":{"name":"first","args":{"value":1}}}]}}]}
            """;
        const string secondEvent = """
            {"candidates":[{"content":{"parts":[{"functionCall":{"name":"second","args":{"value":2}}}]}}]}
            """;

        using var first = JsonDocument.Parse(AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(
            firstEvent, "gemini-3-pro", "stream-1", toolCallIndexOffset: 0));
        using var second = JsonDocument.Parse(AntigravityResponseAdapter.AntigravitySseEventToChatCompletionsChunk(
            secondEvent, "gemini-3-pro", "stream-1", toolCallIndexOffset: 1));
        var firstCall = first.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0];
        var secondCall = second.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0];

        Assert.Equal(0, firstCall.GetProperty("index").GetInt32());
        Assert.Equal(1, secondCall.GetProperty("index").GetInt32());
        Assert.NotEqual(firstCall.GetProperty("id").GetString(), secondCall.GetProperty("id").GetString());
    }

    [Fact]
    public void Antigravity_responses_without_response_ids_do_not_reuse_tool_call_ids()
    {
        const string response = """
            {"candidates":[{"content":{"parts":[{"functionCall":{"name":"lookup","args":{"value":1}}}]},"finishReason":"STOP"}]}
            """;

        using var first = JsonDocument.Parse(AntigravityResponseAdapter.AntigravityResponseToChatCompletions(response, "gemini-3-pro"));
        using var second = JsonDocument.Parse(AntigravityResponseAdapter.AntigravityResponseToChatCompletions(response, "gemini-3-pro"));
        var firstId = first.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("tool_calls")[0].GetProperty("id").GetString();
        var secondId = second.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("tool_calls")[0].GetProperty("id").GetString();

        Assert.NotEqual(firstId, secondId);
    }

    [Fact]
    public void Malformed_payloads_throw_sanitized_protocol_errors()
    {
        var requestException = Assert.Throws<AntigravityProtocolException>(() =>
            AntigravityRequestAdapter.ChatCompletionsToAntigravity("secret malformed body {", "project"));
        Assert.Equal("invalid_request_error", requestException.Code);
        Assert.DoesNotContain("secret", requestException.Message, StringComparison.Ordinal);

        var responseException = Assert.Throws<AntigravityProtocolException>(() =>
            AntigravityResponseAdapter.AntigravityResponseToChatCompletions("not json", "m"));
        Assert.Equal("invalid_protocol_payload", responseException.Code);
        Assert.DoesNotContain("not json", responseException.Message, StringComparison.Ordinal);
    }
}

