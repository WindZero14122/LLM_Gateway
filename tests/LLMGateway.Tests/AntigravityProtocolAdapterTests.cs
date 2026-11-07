using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Antigravity;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Tests;

public sealed class AntigravityProtocolAdapterTests
{
    [Theory]
    [InlineData("gemini-4-argon", null, "medium")]
    [InlineData("gemini-4-argon", "high", "high")]
    [InlineData("gemini-4-argon-low", null, "low")]
    [InlineData("gemini-4-argon-low", "high", "low")]
    [InlineData("antigravity-gemini-4-argon", "low", "low")]
    public void Argon_routes_tier_and_thinking_configuration(string model, string? effort, string expected)
    {
        var input = JsonSerializer.Serialize(new { model, reasoning_effort = effort, max_tokens = 123, messages = new[] { new { role = "user", content = "hi" } } });
        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "project"));
        Assert.Equal("gemini-4-argon-" + expected, document.RootElement.GetProperty("model").GetString());
        var config = document.RootElement.GetProperty("request").GetProperty("generationConfig");
        Assert.Equal(123, config.GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal(expected.ToUpperInvariant(), config.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        Assert.True(config.GetProperty("thinkingConfig").GetProperty("includeThoughts").GetBoolean());
    }

    [Fact]
    public void Argon_default_output_limit_and_invalid_effort_are_handled()
    {
        const string request = """{"model":"gemini-4-argon","messages":[{"role":"user","content":"hi"}]}""";
        using var result = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(request, "project"));
        Assert.Equal(65536, result.RootElement.GetProperty("request").GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
        const string invalid = """{"model":"gemini-4-argon","reasoning_effort":"max","messages":[]}""";
        var error = Assert.Throws<AntigravityProtocolException>(() => AntigravityRequestAdapter.ChatCompletionsToAntigravity(invalid, "project"));
        Assert.Equal("reasoning_effort", error.Parameter);
    }
    [Theory]
    [InlineData("{\"url\":\"https://example.com/clip.mp4?token=sample\"}", "video/mp4")]
    [InlineData("\"http://example.com/clip.WEBM\"", "video/webm")]
    [InlineData("{\"url\":\"https://example.com/opaque\",\"mime_type\":\"video/quicktime\"}", "video/quicktime")]
    public void Chat_video_urls_map_to_file_data_without_fetching(string video, string mimeType)
    {
        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(
            VideoRequest(video), "project"));
        var part = document.RootElement.GetProperty("request").GetProperty("contents")[0].GetProperty("parts")[0];
        Assert.Equal(mimeType, part.GetProperty("fileData").GetProperty("mimeType").GetString());
        using var source = JsonDocument.Parse(video);
        var url = source.RootElement.ValueKind == JsonValueKind.String
            ? source.RootElement.GetString()!
            : source.RootElement.GetProperty("url").GetString()!;
        Assert.Equal(new Uri(url).AbsoluteUri, part.GetProperty("fileData").GetProperty("fileUri").GetString());
        Assert.False(part.TryGetProperty("inlineData", out _));
    }

    [Theory]
    [InlineData("{\"url\":\"data:video/mp4;base64,AQID\"}")]
    [InlineData("{\"url\":\"data:video/mp4;base64,AQID\",\"mime_type\":\"video/mp4\"}")]
    public void Chat_inline_video_preserves_mime_and_base64(string video)
    {
        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(
            VideoRequest(video), "project"));
        var data = document.RootElement.GetProperty("request").GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("inlineData");
        Assert.Equal("video/mp4", data.GetProperty("mimeType").GetString());
        Assert.Equal("AQID", data.GetProperty("data").GetString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"url\":1}")]
    [InlineData("{\"url\":\"file:///C:/clip.mp4\"}")]
    [InlineData("{\"url\":\"gs://bucket/clip.mp4\"}")]
    [InlineData("{\"url\":\"https://user:secret@example.com/clip.mp4\"}")]
    [InlineData("{\"url\":\"https://example.com/no-extension\"}")]
    [InlineData("{\"url\":\"https://example.com/image.png\"}")]
    [InlineData("{\"url\":\"https://example.com/clip.mp4\",\"mime_type\":\"image/png\"}")]
    [InlineData("{\"url\":\"https://example.com/clip.mp4\",\"mime_type\":null}")]
    [InlineData("{\"url\":\"https://example.com/clip.mp4\",\"mime_type\":\"video/mp4; charset=utf8\"}")]
    [InlineData("{\"url\":\"https://example.com/clip.mp4\",\"videoMetadata\":{\"fps\":1}}")]
    [InlineData("{\"url\":\"data:image/png;base64,AQID\"}")]
    [InlineData("{\"url\":\"data:video/mp4;base64,\"}")]
    [InlineData("{\"url\":\"data:video/mp4;base64,not-base64!\"}")]
    [InlineData("{\"url\":\"data:video/mp4;base64,A\"}")]
    [InlineData("{\"url\":\"data:video/mp4;notbase64,AQID\"}")]
    [InlineData("{\"url\":\"data:video/mp4;charset=utf8;base64,AQID\"}")]
    [InlineData("{\"url\":\"data:video/mp4;base64,AQID\",\"mime_type\":\"video/webm\"}")]
    public void Invalid_video_fields_throw_sanitized_protocol_errors(string video)
    {
        var error = Assert.Throws<AntigravityProtocolException>(() =>
            AntigravityRequestAdapter.ChatCompletionsToAntigravity(VideoRequest(video), "project"));
        Assert.Equal("invalid_request_error", error.Code);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Video_metadata_at_content_part_level_is_rejected()
    {
        var request = VideoRequest("\"https://example.com/clip.mp4\"")
            .Replace("\"type\":\"video_url\"", "\"videoMetadata\":{\"fps\":1},\"type\":\"video_url\"", StringComparison.Ordinal);
        Assert.Throws<AntigravityProtocolException>(() =>
            AntigravityRequestAdapter.ChatCompletionsToAntigravity(request, "project"));
    }

    [Fact]
    public void Claude_models_reject_video_content_instead_of_using_gemini_payload()
    {
        var request = VideoRequest("\"https://example.com/clip.mp4\"")
            .Replace("gemini-3-pro", "claude-sonnet-4-5", StringComparison.Ordinal);

        var error = Assert.Throws<AntigravityProtocolException>(() =>
            AntigravityRequestAdapter.ChatCompletionsToAntigravity(request, "project"));

        Assert.Equal("invalid_request_error", error.Code);
        Assert.Contains("only enabled for Gemini", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gemini-3-pro", true)]
    [InlineData("claude-sonnet-4-5", false)]
    public void Json_object_response_format_maps_only_for_gemini(string model, bool expected)
    {
        var request = JsonSerializer.Serialize(new { model, messages = new[] { new { role = "user", content = "Return JSON" } }, response_format = new { type = "json_object" } });
        using var document = JsonDocument.Parse(AntigravityRequestAdapter.ChatCompletionsToAntigravity(request, "project"));
        var root = document.RootElement.GetProperty("request");
        if (expected)
        {
            Assert.Equal("application/json", root.GetProperty("generationConfig").GetProperty("responseMimeType").GetString());
        }
        else
        {
            Assert.False(root.TryGetProperty("generationConfig", out _));
        }
    }

    private static string VideoRequest(string video) =>
        "{\"model\":\"gemini-3-pro\",\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"video_url\",\"video_url\":" + video + "}]}]}";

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

    [Fact]
    public void ChatCompletionsToAntigravity_populates_labels_and_model_enum_for_argon()
    {
        const string input = """
            {
                "model": "gemini-4-argon",
                "messages": [{ "role": "user", "content": "hi" }]
            }
            """;

        var wire = AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "my-proj");
        using var doc = JsonDocument.Parse(wire);
        var root = doc.RootElement;
        Assert.Equal("gemini-4-argon-medium", root.GetProperty("model").GetString());
        Assert.Equal("my-proj", root.GetProperty("project").GetString());

        var req = root.GetProperty("request");
        var labels = req.GetProperty("labels");
        Assert.Equal("MODEL_PLACEHOLDER_M418", labels.GetProperty("model_enum").GetString());
        Assert.Equal("1", labels.GetProperty("last_step_index").GetString());
        Assert.Equal("false", labels.GetProperty("used_claude").GetString());
        Assert.False(string.IsNullOrWhiteSpace(labels.GetProperty("trajectory_id").GetString()));

        var gen = req.GetProperty("generationConfig");
        Assert.Equal(65536, gen.GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("MEDIUM", gen.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        Assert.True(gen.GetProperty("thinkingConfig").GetProperty("includeThoughts").GetBoolean());
    }

    [Fact]
    public void ChatCompletionsToAntigravity_excludes_placeholder_project()
    {
        const string input = """
            {
                "model": "gemini-4-argon-high",
                "messages": [{ "role": "user", "content": "test" }]
            }
            """;

        var wire = AntigravityRequestAdapter.ChatCompletionsToAntigravity(input, "inductive-dreamer-qrkws");
        using var doc = JsonDocument.Parse(wire);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("project", out _));
        Assert.Equal("gemini-4-argon-high", root.GetProperty("model").GetString());

        var labels = root.GetProperty("request").GetProperty("labels");
        Assert.Equal("MODEL_PLACEHOLDER_M417", labels.GetProperty("model_enum").GetString());
    }

    [Fact]
    public void Antigravity_options_user_agent_meets_minimum_version_gate()
    {
        var options = AntigravityOAuthOptions.CreateDefault();
        Assert.Contains("antigravity/hub/3.0.0", options.UserAgent, StringComparison.Ordinal);
        Assert.Contains("antigravity/hub/3.0.0", options.OnboardUserAgent, StringComparison.Ordinal);
    }
}
