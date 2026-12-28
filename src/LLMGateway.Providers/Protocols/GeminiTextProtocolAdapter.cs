using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Providers.Protocols;

/// <summary>Translates the text subset of Chat Completions to Gemini's native GenerateContent contract.</summary>
public static class GeminiTextProtocolAdapter
{
    public static bool IsOfficialEndpoint(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return false;
        try { _ = CreateEndpoint(uri, "gemini", streaming: false); return true; }
        catch (ArgumentException) { return false; }
    }

    public static Uri CreateEndpoint(Uri serviceRoot, string modelId, bool streaming, bool customModelEndpoint = false)
    {
        ArgumentNullException.ThrowIfNull(serviceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        const string prefix = "models/";
        var name = modelId.StartsWith(prefix, StringComparison.Ordinal) ? modelId[prefix.Length..] : modelId;
        if (name.Length is < 1 or > 200 || name is "." or ".." ||
            name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new ArgumentException("Gemini requires a Gemini Developer API model ID.", nameof(modelId));

        if (customModelEndpoint && (!serviceRoot.IsAbsoluteUri || !SpecialModelEndpointPolicy.TryReadBaseUrl(serviceRoot.AbsoluteUri, out _)))
            throw new ArgumentException("Use a valid custom Gemini API base URL.", nameof(serviceRoot));
        if (!customModelEndpoint && (!serviceRoot.IsAbsoluteUri || serviceRoot.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(serviceRoot.IdnHost, "generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
            !serviceRoot.IsDefaultPort || serviceRoot.UserInfo.Length != 0 ||
            serviceRoot.Query.Length != 0 || serviceRoot.Fragment.Length != 0))
            throw new ArgumentException("Use the official HTTPS Gemini Developer API base URL.", nameof(serviceRoot));

        var path = serviceRoot.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase))
            path += "/";
        else if (path.Length == 0 || customModelEndpoint)
            path += "/v1beta/";
        else
            throw new ArgumentException("Use the Gemini API root or a v1/v1beta base URL.", nameof(serviceRoot));

        var action = streaming ? "streamGenerateContent" : "generateContent";
        return new UriBuilder(serviceRoot)
        {
            Path = path + "models/" + name + ":" + action,
            Query = streaming ? "alt=sse" : ""
        }.Uri;
    }

    public static string BuildRequest(string chatJson)
    {
        if (JsonNode.Parse(chatJson) is not JsonObject chat || chat["messages"] is not JsonArray messages || messages.Count == 0)
            throw new ArgumentException("A nonempty messages array is required.", nameof(chatJson));
        if (chat["tools"] is JsonArray { Count: > 0 } || chat["functions"] is JsonArray { Count: > 0 } ||
            chat.ContainsKey("tool_choice") || chat.ContainsKey("function_call"))
            throw new NotSupportedException("The Gemini text adapter does not support tool calls.");

        if (chat["response_format"] is JsonObject format && ReadString(format["type"]) is not (null or "text"))
            throw new NotSupportedException("Structured response formats are not supported by the Gemini text adapter.");
        if (chat["modalities"] is JsonArray modalities && modalities.Any(item => ReadString(item) != "text"))
            throw new NotSupportedException("Only text output is supported by the Gemini text adapter.");

        var contents = new JsonArray();
        var instructions = new JsonArray();
        foreach (var item in messages)
        {
            if (item is not JsonObject message || message["role"] is not JsonValue roleValue ||
                !roleValue.TryGetValue<string>(out var role) ||
                message["tool_calls"] is JsonArray { Count: > 0 } || message.ContainsKey("function_call"))
                throw new NotSupportedException("Only unstructured text turns are supported.");
            var parts = ReadTextParts(message["content"]);
            if (role is "system" or "developer")
            {
                foreach (var part in parts) instructions.Add(part!.DeepClone());
                continue;
            }

            contents.Add(new JsonObject
            {
                ["role"] = role switch
                {
                    "user" => "user",
                    "assistant" => "model",
                    _ => throw new NotSupportedException("Unsupported Gemini text message role.")
                },
                ["parts"] = parts
            });
        }

        if (contents.Count == 0) throw new ArgumentException("At least one conversational turn is required.", nameof(chatJson));
        var result = new JsonObject { ["contents"] = contents };
        if (instructions.Count > 0)
            result["systemInstruction"] = new JsonObject { ["parts"] = instructions };

        var generation = new JsonObject();
        Copy("temperature", "temperature");
        Copy("top_p", "topP");
        Copy("seed", "seed");
        Copy("stop", "stopSequences");
        if (generation["stopSequences"] is JsonValue stop && stop.TryGetValue<string>(out var stopText))
            generation["stopSequences"] = new JsonArray(JsonValue.Create(stopText));
        Copy("n", "candidateCount");
        if (chat["max_completion_tokens"] is not null) Copy("max_completion_tokens", "maxOutputTokens");
        else Copy("max_tokens", "maxOutputTokens");
        if (generation.Count != 0) result["generationConfig"] = generation;
        return result.ToJsonString();

        void Copy(string source, string target)
        {
            if (chat[source] is { } value) generation[target] = value.DeepClone();
        }
    }

    public static string ConvertCompletion(string nativeJson, string publicModelId)
    {
        var root = JsonNode.Parse(nativeJson) as JsonObject ?? throw new JsonException("Invalid Gemini response.");
        var choices = new JsonArray();
        if (root["candidates"] is JsonArray entries)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var candidate = entries[i] as JsonObject ?? throw new JsonException("Invalid Gemini candidate.");
                var reason = ReadString(candidate["finishReason"]);
                choices.Add(new JsonObject
                {
                    ["index"] = candidate["index"]?.DeepClone() ?? JsonValue.Create(i),
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = ReadVisibleText(candidate) },
                    ["finish_reason"] = FinishReason(reason)
                });
            }
        }

        if (choices.Count == 0)
        {
            if (root["promptFeedback"] is JsonObject feedback && !string.IsNullOrWhiteSpace(ReadString(feedback["blockReason"])))
                choices.Add(new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "" },
                    ["finish_reason"] = "content_filter"
                });
            else
                throw new JsonException("Gemini response did not include a candidate.");
        }

        var result = new JsonObject
        {
            ["id"] = ReadString(root["responseId"]) ?? "chatcmpl-" + Guid.NewGuid().ToString("N"),
            ["object"] = "chat.completion",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = publicModelId,
            ["choices"] = choices
        };
        if (ConvertUsage(root["usageMetadata"]) is { } usage) result["usage"] = usage;
        return result.ToJsonString();
    }

    internal static string ReadVisibleText(JsonObject candidate)
        => candidate["content"] is JsonObject content && content["parts"] is JsonArray parts
            ? string.Concat(parts.OfType<JsonObject>()
                .Where(part => part["thought"] is not JsonValue flag || !flag.TryGetValue<bool>(out var thought) || !thought)
                .Select(part => ReadString(part["text"])))
            : "";

    internal static JsonObject? ConvertUsage(JsonNode? node)
    {
        if (node is not JsonObject usage) return null;
        var result = new JsonObject();
        CopyIfPresent("promptTokenCount", "prompt_tokens");
        CopyIfPresent("totalTokenCount", "total_tokens");
        var candidates = AsCount(usage["candidatesTokenCount"]);
        var thoughts = AsCount(usage["thoughtsTokenCount"]);
        if (candidates.HasValue || thoughts.HasValue)
            result["completion_tokens"] = (candidates ?? 0L) + (thoughts ?? 0L);
        if (thoughts.HasValue)
            result["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = thoughts.Value };
        if (AsCount(usage["cachedContentTokenCount"]) is long cache)
            result["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cache };
        return result.Count == 0 ? null : result;

        void CopyIfPresent(string from, string to)
        {
            if (AsCount(usage[from]) is long count) result[to] = count;
        }

        static long? AsCount(JsonNode? n)
            => n is JsonValue value && value.TryGetValue<long>(out var count) && count is >= 0 and <= int.MaxValue ? count : null;
    }

    internal static string? FinishReason(string? reason) => reason switch
    {
        null or "" or "FINISH_REASON_UNSPECIFIED" => null,
        "STOP" => "stop",
        "MAX_TOKENS" => "length",
        "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "MODEL_ARMOR" => "content_filter",
        _ => null
    };

    internal static string? ReadString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonArray ReadTextParts(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return new JsonArray(new JsonObject { ["text"] = text });
        if (node is not JsonArray array || array.Count == 0)
            throw new NotSupportedException("Only text message content is supported.");
        var parts = new JsonArray();
        foreach (var part in array)
        {
            if (part is not JsonObject obj || obj["type"] is not JsonValue type ||
                !type.TryGetValue<string>(out var name) || name != "text" ||
                obj["text"] is not JsonValue valuePart || !valuePart.TryGetValue<string>(out var partText))
                throw new NotSupportedException("Only text message content parts are supported.");
            parts.Add(new JsonObject { ["text"] = partText });
        }
        return parts;
    }
}
