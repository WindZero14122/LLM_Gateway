using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using System.Text.RegularExpressions;

namespace LLMGateway.Providers;

public static class CommandCodeRequestPolicy
{
    public const int MaxRetries = 4;
    public const int MaxErrorInspectBytes = 64 * 1024;
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];
    private static readonly Regex TransientMessage = new(
        @"^invalid request error trace_id: ([0-9a-f]{32})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static TimeSpan GetRetryDelay(int retryIndex)
    {
        if (retryIndex < 0 || retryIndex >= RetryDelays.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(retryIndex));
        }

        return RetryDelays[retryIndex];
    }

    public static string NormalizeResponsesRequest(string rawJson, string? upstreamModelId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson);
        }
        catch (JsonException)
        {
            return rawJson;
        }

        if (root is not JsonObject request)
        {
            return rawJson;
        }

        var changed = request.Remove("store");
        if (IsDeepSeekV41Flash(upstreamModelId) &&
            request["reasoning"] is JsonObject reasoning &&
            reasoning.Remove("summary"))
        {
            changed = true;
        }

        if (request["tool_choice"] is JsonObject || IsRequired(request["tool_choice"]))
        {
            request["tool_choice"] = "auto";
            changed = true;
        }

        if (request["input"] is JsonArray input)
        {
            for (var index = input.Count - 1; index >= 0; index--)
            {
                if (input[index] is not JsonObject item)
                {
                    continue;
                }

                if (IsCommandCodeUnsupportedInputType(ReadString(item, "type")))
                {
                    input.RemoveAt(index);
                    changed = true;
                    continue;
                }

                if (item.Remove("internal_chat_message_metadata_passthrough"))
                {
                    changed = true;
                }

                if (ReadString(item, "role")?.Equals("developer", StringComparison.OrdinalIgnoreCase) == true)
                {
                    item["role"] = "system";
                    changed = true;
                }
            }

            if (input.OfType<JsonObject>().Any(item =>
                    ReadString(item, "type")?.Equals("function_call_output", StringComparison.OrdinalIgnoreCase) == true))
            {
                var systemMessages = input.OfType<JsonObject>()
                    .Where(item => ReadString(item, "role")?.Equals("system", StringComparison.OrdinalIgnoreCase) == true)
                    .ToArray();
                for (var targetIndex = 0; targetIndex < systemMessages.Length; targetIndex++)
                {
                    var message = systemMessages[targetIndex];
                    var currentIndex = input.IndexOf(message);
                    if (currentIndex != targetIndex)
                    {
                        input.RemoveAt(currentIndex);
                        input.Insert(targetIndex, message);
                        changed = true;
                    }
                }
            }
        }

        return changed ? request.ToJsonString() : rawJson;
    }

    public static bool RequiresPostToolContinuation(string rawJson, string? upstreamModelId)
    {
        if (!IsDeepSeekV41Flash(upstreamModelId) || string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("input", out var input) ||
                input.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            JsonElement? lastUpstreamItem = null;
            foreach (var item in input.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    IsCommandCodeUnsupportedInputType(type.GetString()))
                {
                    continue;
                }

                lastUpstreamItem = item;
            }

            if (lastUpstreamItem is not { ValueKind: JsonValueKind.Object } finalItem ||
                !finalItem.TryGetProperty("type", out var finalType) ||
                finalType.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var typeName = finalType.GetString();
            return string.Equals(typeName, "function_call_output", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(typeName, "custom_tool_call_output", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsRetryableError(
        int statusCode,
        string? responseBody,
        string? upstreamModelId,
        out string? traceId)
    {
        traceId = null;
        if (statusCode != 400 ||
            !IsDeepSeekV41Flash(upstreamModelId) ||
            string.IsNullOrEmpty(responseBody) || EncodingSizeExceedsLimit(responseBody))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                root = nested;
            }

            if (TryReadString(root, "type", out var redirectedType) &&
                !string.Equals(redirectedType, "invalid_request_error", StringComparison.Ordinal))
            {
                return false;
            }

            if (!TryReadString(root, "type", out var type) ||
                !string.Equals(type, "invalid_request_error", StringComparison.Ordinal) ||
                !TryReadTransientTrace(root, out var message))
            {
                return false;
            }

            var match = TransientMessage.Match(message);
            if (!match.Success)
            {
                return false;
            }

            traceId = match.Groups[1].Value;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool EncodingSizeExceedsLimit(string value)
        => System.Text.Encoding.UTF8.GetByteCount(value) > MaxErrorInspectBytes;

    private static bool IsRequired(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) &&
           string.Equals(text, "required", StringComparison.OrdinalIgnoreCase);

    private static bool IsDeepSeekV41Flash(string? upstreamModelId)
    {
        if (string.IsNullOrWhiteSpace(upstreamModelId))
        {
            return false;
        }

        var modelId = upstreamModelId.Trim();
        return modelId.Equals("deepseek/deepseek-v4.1-flash", StringComparison.OrdinalIgnoreCase) ||
               modelId.Equals("deepseek-v4.1-flash", StringComparison.OrdinalIgnoreCase) ||
               modelId.Equals("DeepSeek/DeepSeek-V4.1-Flash", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCommandCodeUnsupportedInputType(string? type)
        => ResponsesReplayItemPolicy.IsToolSearchItem(type);

    private static string? ReadString(JsonObject item, string propertyName)
        => item[propertyName] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool TryReadString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryReadTransientTrace(JsonElement element, out string message)
    {
        message = string.Empty;
        if (!TryReadString(element, "message", out var candidate))
        {
            return false;
        }

        if (TransientMessage.IsMatch(candidate))
        {
            if (!element.TryGetProperty("code", out var code) ||
                code.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) ||
                code.ValueKind == JsonValueKind.String && code.GetString() is { Length: > 0 })
            {
                return false;
            }

            message = candidate;
            return true;
        }

        if (!candidate.TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var nested = JsonDocument.Parse(candidate);
            var inner = nested.RootElement;
            if (inner.ValueKind != JsonValueKind.Object ||
                !TryReadString(inner, "type", out var innerType) ||
                !string.Equals(innerType, "invalid_request_error", StringComparison.Ordinal) ||
                !inner.TryGetProperty("code", out var innerCode) ||
                innerCode.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) ||
                innerCode.ValueKind == JsonValueKind.String && innerCode.GetString() is { Length: > 0 } ||
                !TryReadString(inner, "message", out var innerMessage) ||
                !TransientMessage.IsMatch(innerMessage))
            {
                return false;
            }

            message = innerMessage;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsResponseEnded(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException requestException && requestException.HttpRequestError == HttpRequestError.ResponseEnded)
            {
                return true;
            }

            if (current is HttpIOException ioException && ioException.HttpRequestError == HttpRequestError.ResponseEnded)
            {
                return true;
            }
        }

        return false;
    }

    public static string GetTransportFailureReason(Exception exception)
        => exception is HttpRequestException requestException
            ? requestException.HttpRequestError.ToString()
            : exception.GetType().Name;
}
