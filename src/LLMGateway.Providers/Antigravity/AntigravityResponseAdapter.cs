using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Providers.Antigravity;

/// <summary>Pure translation from Antigravity/Gemini response payloads to OpenAI Chat Completions.</summary>
public static class AntigravityResponseAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Combines Claude's upstream SSE-only response into one Chat Completions result.</summary>
    public static string AntigravitySseEventsToChatCompletions(IEnumerable<string> events, string model)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var parts = new JsonArray();
        JsonNode? usage = null;
        string? responseId = null;
        string? finishReason = null;
        foreach (var data in events)
        {
            if (string.Equals(data.Trim(), "[DONE]", StringComparison.Ordinal)) break;
            using var document = ParseObject(data, "The Antigravity stream event must be a JSON object.");
            var root = document.RootElement;
            if (root.TryGetProperty("error", out _))
            {
                throw InvalidPayload("The Antigravity stream returned an upstream error.");
            }

            var payload = ResponsePayload(root);
            responseId ??= ReadString(payload, "responseId") ?? ReadString(root, "responseId");
            if (payload.TryGetProperty("usageMetadata", out var eventUsage) && eventUsage.ValueKind == JsonValueKind.Object)
            {
                usage = JsonNode.Parse(eventUsage.GetRawText());
            }

            var candidate = FirstCandidate(payload);
            finishReason = ReadString(candidate, "finishReason") ?? finishReason;
            if (candidate.ValueKind != JsonValueKind.Object ||
                !candidate.TryGetProperty("content", out var content) ||
                !content.TryGetProperty("parts", out var eventParts) || eventParts.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var part in eventParts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object ||
                    (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True))
                {
                    continue;
                }
                parts.Add(JsonNode.Parse(part.GetRawText()));
            }
        }

        if (parts.Count == 0)
        {
            throw InvalidPayload("The Antigravity stream completed without a text or tool response.");
        }

        var candidateResult = new JsonObject
        {
            ["content"] = new JsonObject { ["role"] = "model", ["parts"] = parts },
            ["finishReason"] = finishReason ?? "STOP"
        };
        var response = new JsonObject
        {
            ["responseId"] = responseId ?? NewResponseId(),
            ["candidates"] = new JsonArray(candidateResult)
        };
        if (usage is not null) response["usageMetadata"] = usage;
        return AntigravityResponseToChatCompletions(response.ToJsonString(JsonOptions), model);
    }

    public static string AntigravityResponseToChatCompletions(string rawJson, string model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        using var document = ParseObject(rawJson, "The Antigravity response must be a JSON object.");
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            return new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["message"] = ReadString(error, "message") ?? "The Antigravity request failed.",
                    ["type"] = "upstream_error",
                    ["code"] = ReadString(error, "status") ?? "upstream_error"
                }
            }.ToJsonString(JsonOptions);
        }

        var payload = ResponsePayload(root);
        var responseId = ReadString(root, "responseId") ?? ReadString(payload, "responseId") ?? ReadString(root, "id") ?? NewResponseId();
        var candidate = FirstCandidate(payload);
        var content = candidate.ValueKind == JsonValueKind.Object && candidate.TryGetProperty("content", out var contentElement)
            ? contentElement
            : default;
        var message = new JsonObject { ["role"] = "assistant", ["content"] = null };
        var text = new System.Text.StringBuilder();
        var toolCalls = new JsonArray();
        if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                {
                    index++;
                    continue;
                }

                var isThought = part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True;
                if (!isThought && part.TryGetProperty("text", out var textPart) && textPart.ValueKind == JsonValueKind.String)
                {
                    text.Append(textPart.GetString());
                }
                if (part.TryGetProperty("functionCall", out var functionCall) && functionCall.ValueKind == JsonValueKind.Object)
                {
                    var name = ReadString(functionCall, "name");
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var arguments = functionCall.TryGetProperty("args", out var args)
                            ? args.GetRawText()
                            : "{}";
                        var call = new JsonObject
                        {
                            ["index"] = toolCalls.Count,
                            ["id"] = ReadString(functionCall, "id") ?? CreateCallId(responseId, index),
                            ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments }
                        };
                        CopyThoughtSignature(part, functionCall, call);
                        toolCalls.Add(call);
                    }
                }
                index++;
            }
        }

        if (text.Length > 0) message["content"] = text.ToString();
        if (toolCalls.Count > 0) message["tool_calls"] = toolCalls;

        var finishReason = candidate.ValueKind == JsonValueKind.Object
            ? MapFinishReason(ReadString(candidate, "finishReason"))
            : "stop";
        if (toolCalls.Count > 0 && finishReason is null or "stop") finishReason = "tool_calls";

        var response = new JsonObject
        {
            ["id"] = responseId,
            ["object"] = "chat.completion",
            ["created"] = ReadInt64(payload, "createTime") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = model,
            ["choices"] = new JsonArray
            {
                new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = finishReason }
            }
        };

        if (payload.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var convertedUsage = ConvertUsage(usage);
            if (convertedUsage is not null) response["usage"] = convertedUsage;
        }
        return response.ToJsonString(JsonOptions);
    }

    /// <summary>Converts one Antigravity SSE event payload (without the data: prefix) to an OpenAI stream chunk.</summary>
    public static string AntigravitySseEventToChatCompletionsChunk(
        string eventJson,
        string model,
        string? completionId = null,
        int toolCallIndexOffset = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (string.Equals(eventJson.Trim(), "[DONE]", StringComparison.Ordinal)) return "[DONE]";

        using var document = ParseObject(eventJson, "The Antigravity stream event must be a JSON object.");
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            throw InvalidPayload("The Antigravity stream returned an upstream error.");
        }

        var payload = ResponsePayload(root);
        var responseId = completionId ?? ReadString(root, "responseId") ?? ReadString(payload, "responseId") ?? ReadString(root, "id") ?? NewResponseId();
        var candidate = FirstCandidate(payload);
        var delta = new JsonObject();
        var content = candidate.ValueKind == JsonValueKind.Object && candidate.TryGetProperty("content", out var contentElement)
            ? contentElement
            : default;
        var text = new System.Text.StringBuilder();
        var toolCalls = new JsonArray();
        if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            var partIndex = 0;
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                {
                    partIndex++;
                    continue;
                }

                var isThought = part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True;
                if (!isThought && part.TryGetProperty("text", out var textPart) && textPart.ValueKind == JsonValueKind.String)
                {
                    text.Append(textPart.GetString());
                }
                if (part.TryGetProperty("functionCall", out var functionCall) && functionCall.ValueKind == JsonValueKind.Object)
                {
                    var name = ReadString(functionCall, "name");
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var index = toolCallIndexOffset + toolCalls.Count;
                        var call = new JsonObject
                        {
                            ["index"] = index,
                            ["id"] = ReadString(functionCall, "id") ?? CreateCallId(responseId, index),
                            ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = name }
                        };
                        if (functionCall.TryGetProperty("args", out var args))
                        {
                            ((JsonObject)call["function"]!)["arguments"] = args.GetRawText();
                        }
                        CopyThoughtSignature(part, functionCall, call);
                        toolCalls.Add(call);
                    }
                }
                partIndex++;
            }
        }

        if (text.Length > 0) delta["content"] = text.ToString();
        if (toolCalls.Count > 0) delta["tool_calls"] = toolCalls;
        if (payload.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            delta["role"] = "assistant";
        }

        var upstreamFinishReason = candidate.ValueKind == JsonValueKind.Object
            ? ReadString(candidate, "finishReason")
            : null;
        var finishReason = upstreamFinishReason?.ToUpperInvariant() switch
        {
            "STOP" => toolCalls.Count > 0 ? "tool_calls" : "stop",
            "MAX_TOKENS" => "length",
            "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" => "content_filter",
            _ => null
        };
        if (delta.Count == 0 && finishReason is null) delta["role"] = "assistant";

        var chunk = new JsonObject
        {
            ["id"] = responseId,
            ["object"] = "chat.completion.chunk",
            ["created"] = ReadInt64(payload, "createTime") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = model,
            ["choices"] = new JsonArray
            {
                new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finishReason }
            }
        };
        if (payload.TryGetProperty("usageMetadata", out usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var convertedUsage = ConvertUsage(usage);
            if (convertedUsage is not null) chunk["usage"] = convertedUsage;
        }
        return chunk.ToJsonString(JsonOptions);
    }

    private static JsonElement FirstCandidate(JsonElement root)
        => root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0
            ? candidates[0]
            : default;

    private static JsonElement ResponsePayload(JsonElement root)
        => root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object
            ? response
            : root;

    private static void CopyThoughtSignature(JsonElement part, JsonElement functionCall, JsonObject call)
    {
        var signature = ReadString(part, "thoughtSignature") ?? ReadString(functionCall, "thoughtSignature");
        if (string.IsNullOrWhiteSpace(signature)) return;

        call["extra_content"] = new JsonObject
        {
            ["google"] = new JsonObject { ["thought_signature"] = signature }
        };
    }

    private static string CreateCallId(string? streamId, int index)
    {
        var seed = (streamId ?? string.Empty) + ":" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed));
        return "call_" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static string NewResponseId() => "chatcmpl-antigravity-" + Guid.NewGuid().ToString("N");

    private static JsonObject? ConvertUsage(JsonElement usage)
    {
        var prompt = ReadInt64(usage, "promptTokenCount");
        var candidates = ReadInt64(usage, "candidatesTokenCount");
        var thoughts = ReadInt64(usage, "thoughtsTokenCount");
        var total = ReadInt64(usage, "totalTokenCount");
        if (prompt is null && candidates is null && thoughts is null && total is null) return null;

        var result = new JsonObject();
        if (prompt is not null) result["prompt_tokens"] = prompt.Value;

        // 根据 Google 官方计费/用量口径，output tokens 包含 candidates 与 thoughts；
        // 如果两者均存在，合并为 completion_tokens，并在 completion_tokens_details 中单独提供 reasoning_tokens。
        long? completion = null;
        if (candidates is not null || thoughts is not null)
        {
            completion = (candidates ?? 0L) + (thoughts ?? 0L);
            result["completion_tokens"] = completion.Value;
        }

        if (total is not null) result["total_tokens"] = total.Value;

        if (ReadInt64(usage, "cachedContentTokenCount") is { } cached)
        {
            result["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached };
        }

        if (thoughts is not null)
        {
            result["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = thoughts.Value };
        }

        return result;
    }

    private static string? MapFinishReason(string? reason)
        => reason?.ToUpperInvariant() switch
        {
            "STOP" => "stop",
            "MAX_TOKENS" => "length",
            "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" => "content_filter",
            "MALFORMED_FUNCTION_CALL" or "UNEXPECTED_TOOL_CALL" => "tool_calls",
            _ => reason is null ? null : "stop"
        };

    private static JsonDocument ParseObject(string json, string message)
    {
        try
        {
            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
            throw InvalidPayload(message);
        }
        catch (JsonException)
        {
            throw InvalidPayload("The Antigravity response contains malformed JSON.");
        }
    }

    private static string? ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadInt64(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result)
            ? result
            : null;

    private static AntigravityProtocolException InvalidPayload(string message)
        => new("invalid_protocol_payload", message);
}

