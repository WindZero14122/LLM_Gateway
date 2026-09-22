using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Providers.Protocols;

/// <summary>Stable error raised when a request cannot be represented by the target protocol.</summary>
public sealed class ProtocolAdapterException : InvalidOperationException
{
    public ProtocolAdapterException(string code, string message, string? parameter = null)
        : base(message)
    {
        Code = string.IsNullOrWhiteSpace(code) ? "unsupported_protocol_feature" : code;
        Parameter = parameter;
    }

    public string Code { get; }

    public string? Parameter { get; }
}

/// <summary>
/// Converts the supported OpenAI Chat Completions and Responses JSON shapes.
/// The adapter deliberately rejects semantics that cannot be preserved instead
/// of silently dropping them.
/// </summary>
public static class OpenAiProtocolAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static string ChatCompletionsToResponses(string rawJson, string upstreamModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamModelId);
        using var document = ParseObject(rawJson, "The Chat Completions request must be a JSON object.");
        var root = document.RootElement;
        _ = RequiredString(root, "model");
        var output = new JsonObject
        {
            ["model"] = upstreamModelId,
            ["input"] = ConvertMessages(RequiredArray(root, "messages")),
            ["store"] = false,
            ["stream"] = OptionalBoolean(root, "stream")
        };

        output["text"] = new JsonObject
        {
            ["format"] = new JsonObject { ["type"] = "text" }
        };

        if (root.TryGetProperty("max_completion_tokens", out var maxCompletionTokens))
        {
            output["max_output_tokens"] = Clone(maxCompletionTokens);
        }
        else if (root.TryGetProperty("max_tokens", out var maxTokens))
        {
            output["max_output_tokens"] = Clone(maxTokens);
        }

        CopyOptional(root, output, "temperature", "top_p", "parallel_tool_calls", "service_tier", "metadata");

        if (root.TryGetProperty("user", out var user))
        {
            output["safety_identifier"] = Clone(user);
        }

        if (root.TryGetProperty("reasoning_effort", out var reasoningEffort))
        {
            if (reasoningEffort.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(reasoningEffort.GetString()))
            {
                throw Unsupported("reasoning_effort must be a non-empty string.", "reasoning_effort");
            }

            output["reasoning"] = new JsonObject { ["effort"] = reasoningEffort.GetString() };
        }

        if (root.TryGetProperty("response_format", out var responseFormat))
        {
            output["text"] = new JsonObject { ["format"] = ConvertResponseFormat(responseFormat) };
        }

        if (root.TryGetProperty("tools", out var tools))
        {
            output["tools"] = ConvertTools(tools);
        }

        if (root.TryGetProperty("tool_choice", out var toolChoice))
        {
            output["tool_choice"] = ConvertToolChoice(toolChoice);
        }

        ValidateUnsupportedFields(root);
        return output.ToJsonString(JsonOptions);
    }

    public static string ResponsesToChatCompletions(string rawJson, string downstreamModelId)
    {
        using var document = ParseObject(rawJson, "The Responses response must be a JSON object.");
        var root = document.RootElement;
        if (root.TryGetProperty("error", out _))
        {
            // Error envelopes are already understood by OpenAI-compatible clients.
            return rawJson;
        }

        var text = new System.Text.StringBuilder();
        var reasoning = new System.Text.StringBuilder();
        var toolCalls = new JsonArray();
        var hasFunctionCall = false;

        if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var typeElement))
                {
                    continue;
                }

                switch (typeElement.GetString())
                {
                    case "message":
                        AppendOutputMessage(item, text);
                        break;
                    case "function_call":
                        hasFunctionCall = true;
                        toolCalls.Add(ConvertFunctionCall(item, toolCalls.Count));
                        break;
                    case "reasoning":
                        AppendReasoning(item, reasoning);
                        break;
                }
            }
        }

        var message = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = text.Length == 0 ? null : text.ToString()
        };
        if (hasFunctionCall)
        {
            message["tool_calls"] = toolCalls;
        }

        var status = root.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String
            ? statusElement.GetString()
            : null;
        var finishReason = hasFunctionCall
            ? "tool_calls"
            : status == "incomplete"
                ? ReadIncompleteReason(root) switch
                {
                    "content_filter" => "content_filter",
                    _ => "length"
                }
                : "stop";

        var result = new JsonObject
        {
            ["id"] = ReadString(root, "id") ?? "chatcmpl-adapted",
            ["object"] = "chat.completion",
            ["created"] = ReadInt64(root, "created_at") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = downstreamModelId,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = message,
                    ["finish_reason"] = finishReason
                }
            }
        };

        var usage = ConvertUsage(root);
        if (usage is not null)
        {
            result["usage"] = usage;
        }

        if (reasoning.Length > 0)
        {
            message["reasoning_content"] = reasoning.ToString();
        }

        return result.ToJsonString(JsonOptions);
    }

    private static JsonArray ConvertMessages(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("messages must be an array.", "messages");
        }

        var result = new JsonArray();
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("Each message must be an object.", "messages");
            }

            var role = RequiredString(message, "role");
            if (string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                var callId = RequiredString(message, "tool_call_id");
                result.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = callId,
                    ["output"] = ConvertToolOutput(message.TryGetProperty("content", out var toolContent) ? toolContent : default)
                });
                continue;
            }

            var content = message.TryGetProperty("content", out var contentElement)
                ? ConvertContent(contentElement)
                : new JsonArray();
            if (content.Count > 0)
            {
                result.Add(new JsonObject
                {
                    ["role"] = role,
                    ["content"] = content
                });
            }

            if (message.TryGetProperty("tool_calls", out var toolCalls))
            {
                if (toolCalls.ValueKind != JsonValueKind.Array)
                {
                    throw Unsupported("assistant.tool_calls must be an array.", "messages.tool_calls");
                }

                foreach (var call in toolCalls.EnumerateArray())
                {
                    if (call.ValueKind != JsonValueKind.Object ||
                        !call.TryGetProperty("function", out var function) ||
                        function.ValueKind != JsonValueKind.Object)
                    {
                        throw Unsupported("Only function tool calls can be adapted.", "messages.tool_calls");
                    }

                    result.Add(new JsonObject
                    {
                        ["type"] = "function_call",
                        ["call_id"] = RequiredString(call, "id"),
                        ["name"] = RequiredString(function, "name"),
                        ["arguments"] = ReadString(function, "arguments") ?? "{}"
                    });
                }
            }
        }

        return result;
    }

    private static JsonArray ConvertContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return new JsonArray
            {
                new JsonObject { ["type"] = "input_text", ["text"] = content.GetString() ?? string.Empty }
            };
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("Message content must be a string or an array.", "messages.content");
        }

        var result = new JsonArray();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("Message content parts must be objects.", "messages.content");
            }

            var type = RequiredString(part, "type");
            switch (type)
            {
                case "text":
                    result.Add(new JsonObject { ["type"] = "input_text", ["text"] = RequiredString(part, "text") });
                    break;
                case "input_text":
                    result.Add(Clone(part));
                    break;
                case "image_url":
                    if (!part.TryGetProperty("image_url", out var image) || image.ValueKind != JsonValueKind.Object)
                    {
                        throw Unsupported("image_url must be an object with a url field.", "messages.content.image_url");
                    }

                    var imageUrl = RequiredString(image, "url");
                    var imageInput = new JsonObject { ["type"] = "input_image", ["image_url"] = imageUrl };
                    if (image.TryGetProperty("detail", out var detail))
                    {
                        imageInput["detail"] = Clone(detail);
                    }

                    result.Add(imageInput);
                    break;
                case "input_image":
                    result.Add(Clone(part));
                    break;
                default:
                    throw Unsupported($"Content part '{type}' is not supported by the first protocol adapter.", "messages.content.type");
            }
        }

        return result;
    }

    private static string ConvertToolOutput(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var text = new System.Text.StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && ReadString(part, "text") is { } value)
                {
                    text.Append(value);
                }
            }

            return text.ToString();
        }

        return content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? string.Empty : content.GetRawText();
    }

    private static JsonArray ConvertTools(JsonElement tools)
    {
        if (tools.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported("tools must be an array.", "tools");
        }

        var result = new JsonArray();
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object || !string.Equals(ReadString(tool, "type"), "function", StringComparison.OrdinalIgnoreCase))
            {
                throw Unsupported("Only function tools can be adapted in the first phase.", "tools.type");
            }

            if (!tool.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
            {
                throw Unsupported("A function tool must contain a function object.", "tools.function");
            }

            var converted = new JsonObject
            {
                ["type"] = "function",
                ["name"] = RequiredString(function, "name")
            };
            CopyOptional(function, converted, "description", "parameters", "strict");
            result.Add(converted);
        }

        return result;
    }

    private static JsonNode ConvertToolChoice(JsonElement choice)
    {
        if (choice.ValueKind == JsonValueKind.String)
        {
            var value = choice.GetString();
            return value is "none" or "auto" or "required"
                ? JsonValue.Create(value)!
                : throw Unsupported($"tool_choice '{value}' is not supported.", "tool_choice");
        }

        if (choice.ValueKind == JsonValueKind.Object &&
            string.Equals(ReadString(choice, "type"), "function", StringComparison.OrdinalIgnoreCase) &&
            choice.TryGetProperty("function", out var function))
        {
            return new JsonObject { ["type"] = "function", ["name"] = RequiredString(function, "name") };
        }

        throw Unsupported("Only none, auto, required, or a named function tool_choice is supported.", "tool_choice");
    }

    private static JsonObject ConvertResponseFormat(JsonElement responseFormat)
    {
        if (responseFormat.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("response_format must be an object.", "response_format");
        }

        return ReadString(responseFormat, "type") switch
        {
            "text" => new JsonObject { ["type"] = "text" },
            "json_object" => new JsonObject { ["type"] = "json_object" },
            "json_schema" => ConvertJsonSchemaFormat(responseFormat),
            _ => throw Unsupported("The response_format type is not supported.", "response_format.type")
        };
    }

    private static JsonObject ConvertJsonSchemaFormat(JsonElement responseFormat)
    {
        if (!responseFormat.TryGetProperty("json_schema", out var schema) || schema.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported("json_schema response_format requires a json_schema object.", "response_format.json_schema");
        }

        var result = new JsonObject { ["type"] = "json_schema" };
        CopyOptional(schema, result, "name", "description", "schema", "strict");
        return result;
    }

    private static void AppendOutputMessage(JsonElement item, System.Text.StringBuilder text)
    {
        if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                string.Equals(ReadString(part, "type"), "output_text", StringComparison.OrdinalIgnoreCase) &&
                ReadString(part, "text") is { } value)
            {
                text.Append(value);
            }
        }
    }

    private static void AppendReasoning(JsonElement item, System.Text.StringBuilder reasoning)
    {
        if (!item.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var part in summary.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && ReadString(part, "text") is { } value)
            {
                reasoning.Append(value);
            }
        }
    }

    private static JsonObject ConvertFunctionCall(JsonElement item, int index)
        => new()
        {
            ["id"] = ReadString(item, "call_id") ?? ReadString(item, "id") ?? $"call_{index}",
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = ReadString(item, "name") ?? string.Empty,
                ["arguments"] = ReadString(item, "arguments") ?? "{}"
            }
        };

    private static JsonObject? ConvertUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new JsonObject();
        CopyRenamedInt(usage, result, "input_tokens", "prompt_tokens");
        CopyRenamedInt(usage, result, "output_tokens", "completion_tokens");
        CopyOptional(usage, result, "total_tokens");
        if (usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object &&
            inputDetails.TryGetProperty("cached_tokens", out var cached))
        {
            result["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = Clone(cached) };
        }

        if (usage.TryGetProperty("output_tokens_details", out var outputDetails) && outputDetails.ValueKind == JsonValueKind.Object &&
            outputDetails.TryGetProperty("reasoning_tokens", out var reasoning))
        {
            result["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = Clone(reasoning) };
        }

        return result.Count == 0 ? null : result;
    }

    private static string? ReadIncompleteReason(JsonElement root)
        => root.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? ReadString(details, "reason")
            : null;

    private static void ValidateUnsupportedFields(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is "model" or "messages" or "stream" or "max_completion_tokens" or "max_tokens" or
                "temperature" or "top_p" or "parallel_tool_calls" or "service_tier" or "metadata" or "user" or
                "reasoning_effort" or "response_format" or "tools" or "tool_choice" or "stream_options")
            {
                continue;
            }

            if (property.Name is "n" or "stop" or "presence_penalty" or "frequency_penalty" or "logit_bias" or
                "logprobs" or "top_logprobs" or "seed" or "modalities" or "audio" or "prediction")
            {
                throw Unsupported($"The Chat Completions parameter '{property.Name}' has no safe Responses mapping yet.", property.Name);
            }

            throw Unsupported($"The Chat Completions parameter '{property.Name}' is not supported by the first protocol adapter.", property.Name);
        }
    }

    private static void CopyOptional(JsonElement source, JsonObject target, params string[] names)
    {
        foreach (var name in names)
        {
            if (source.TryGetProperty(name, out var value))
            {
                target[name] = Clone(value);
            }
        }
    }

    private static void CopyRenamedInt(JsonElement source, JsonObject target, string sourceName, string targetName)
    {
        if (source.TryGetProperty(sourceName, out var value))
        {
            target[targetName] = Clone(value);
        }
    }

    private static JsonDocument ParseObject(string rawJson, string message)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            throw new ProtocolAdapterException("invalid_protocol_payload", message);
        }

        try
        {
            var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw new ProtocolAdapterException("invalid_protocol_payload", message);
            }

            return document;
        }
        catch (JsonException)
        {
            throw new ProtocolAdapterException("invalid_protocol_payload", message, null);
        }
    }

    private static JsonElement RequiredArray(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value
            : throw new ProtocolAdapterException("invalid_protocol_parameter", $"The {name} field must be an array.", name);

    private static string RequiredString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new ProtocolAdapterException("invalid_protocol_parameter", $"The {name} field must be a non-empty string.", name);

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? ReadInt64(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.TryGetInt64(out var result) ? result : null;

    private static bool OptionalBoolean(JsonElement root, string name)
        => !root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.False && value.ValueKind != JsonValueKind.True
            ? false
            : value.GetBoolean();

    private static JsonNode Clone(JsonElement element)
        => JsonNode.Parse(element.GetRawText()) ?? throw new ProtocolAdapterException("invalid_protocol_payload", "A JSON value could not be cloned.");

    private static ProtocolAdapterException Unsupported(string message, string? parameter)
        => new("unsupported_protocol_parameter", message, parameter);
}
