using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.Compatibility;

/// <summary>
/// Converts between OpenAI Chat Completions JSON and the legacy SenseNova
/// fusion-modality Chat API JSON envelope.
/// </summary>
public static class SenseNovaLegacyChatAdapter
{
    private const string LegacyDataProperty = "data";

    /// <summary>Converts an OpenAI-compatible chat request to the legacy SenseNova request shape.</summary>
    public static string AdaptRequest(string openAiJson)
    {
        ArgumentNullException.ThrowIfNull(openAiJson);

        var root = JsonNode.Parse(openAiJson) as JsonObject
            ?? throw new JsonException("The chat request must be a JSON object.");

        var tokenLimit = root["max_new_tokens"]?.DeepClone()
            ?? root["max_tokens"]?.DeepClone()
            ?? root["max_completion_tokens"]?.DeepClone();
        if (tokenLimit is not null)
        {
            root["max_new_tokens"] = tokenLimit;
        }

        root.Remove("max_tokens");
        root.Remove("max_completion_tokens");

        if (root["messages"] is JsonArray messages)
        {
            foreach (var message in messages.OfType<JsonObject>())
            {
                if (message["content"] is not JsonArray content)
                {
                    continue;
                }

                foreach (var part in content.OfType<JsonObject>())
                {
                    if (part["type"] is not JsonValue typeValue ||
                        !typeValue.TryGetValue<string>(out var type) ||
                        !string.Equals(type, "image_url", StringComparison.Ordinal) ||
                        part["image_url"] is not JsonObject imageUrl ||
                        imageUrl["url"] is not JsonValue url)
                    {
                        continue;
                    }

                    part["image_url"] = url.DeepClone();
                }
            }
        }

        return root.ToJsonString();
    }

    /// <summary>Converts a wrapped legacy SenseNova response to OpenAI Chat Completions JSON.</summary>
    public static string AdaptResponse(string legacyJson) => AdaptWrappedJson(legacyJson, streaming: false);

    /// <summary>
    /// Converts one SSE data payload. The optional <c>data:</c> prefix is preserved;
    /// <c>[DONE]</c>, non-wrapper JSON and non-data SSE lines are returned unchanged.
    /// </summary>
    public static string AdaptStreamingData(string legacyData)
    {
        ArgumentNullException.ThrowIfNull(legacyData);

        if (legacyData == "[DONE]" || legacyData == "data: [DONE]")
        {
            return legacyData;
        }

        var hasDataPrefix = legacyData.StartsWith("data:", StringComparison.Ordinal);
        var payload = hasDataPrefix ? legacyData[5..].TrimStart() : legacyData;
        if (payload.Length == 0 ||
            payload.StartsWith(':') ||
            (!hasDataPrefix && (payload.StartsWith("event:", StringComparison.Ordinal) ||
                                payload.StartsWith("id:", StringComparison.Ordinal) ||
                                payload.StartsWith("retry:", StringComparison.Ordinal))))
        {
            return legacyData;
        }

        var adapted = AdaptWrappedJson(payload, streaming: true);
        if (string.Equals(adapted, payload, StringComparison.Ordinal))
        {
            return legacyData;
        }

        return hasDataPrefix ? "data: " + adapted : adapted;
    }

    private static string AdaptWrappedJson(string json, bool streaming)
    {
        var root = JsonNode.Parse(json) as JsonObject
            ?? throw new JsonException("The SenseNova response must be a JSON object.");

        if (root[LegacyDataProperty] is not JsonObject data)
        {
            // Already-standard responses remain byte-for-byte unchanged.
            return json;
        }

        var result = (JsonObject)data.DeepClone();
        result["object"] ??= streaming ? "chat.completion.chunk" : "chat.completion";
        result["id"] ??= "chatcmpl-legacy";
        result["created"] ??= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        result["model"] ??= root["model"]?.DeepClone() ?? "unknown";

        if (result["choices"] is JsonArray choices)
        {
            for (var index = 0; index < choices.Count; index++)
            {
                if (choices[index] is not JsonObject choice)
                {
                    continue;
                }

                choice["index"] ??= index;
                var contentProperty = streaming ? "delta" : "message";
                if (choice[contentProperty] is JsonValue text && text.TryGetValue<string>(out var value))
                {
                    choice[contentProperty] = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = value
                    };
                }
                else if (choice[contentProperty] is JsonObject contentObject)
                {
                    contentObject["role"] ??= "assistant";
                }
            }
        }
        else
        {
            result["choices"] ??= new JsonArray();
        }

        if (!streaming && result["usage"] is JsonObject usage)
        {
            usage["prompt_tokens"] ??= ReadInteger(usage, "input_tokens") ?? 0;
            usage["completion_tokens"] ??= ReadInteger(usage, "output_tokens") ?? 0;
            usage["total_tokens"] ??= ReadInteger(usage, "prompt_tokens") + ReadInteger(usage, "completion_tokens");
        }

        // Keep envelope-level extensions (including the vendor status field) unless
        // the response data already defines the same property.
        foreach (var (key, value) in root)
        {
            if (!string.Equals(key, LegacyDataProperty, StringComparison.Ordinal) && !result.ContainsKey(key))
            {
                result[key] = value?.DeepClone();
            }
        }

        return result.ToJsonString();
    }

    private static int? ReadInteger(JsonObject obj, string propertyName)
    {
        return obj[propertyName] is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : null;
    }
}
