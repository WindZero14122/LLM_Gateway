using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LLMGateway.Providers;

public static class CommandCodeRequestPolicy
{
    public const int MaxRetries = 2;
    public const int MaxErrorInspectBytes = 64 * 1024;
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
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
        if (request["tool_choice"] is JsonObject || IsRequired(request["tool_choice"]))
        {
            request["tool_choice"] = "auto";
            changed = true;
        }

        if (request["input"] is JsonArray input)
        {
            foreach (var item in input.OfType<JsonObject>())
            {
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

    public static bool IsRetryableError(
        int statusCode,
        string? responseBody,
        string? upstreamModelId,
        out string? traceId)
    {
        traceId = null;
        if (statusCode != 400 ||
            upstreamModelId?.Contains("deepseek/deepseek-v4.1-flash", StringComparison.OrdinalIgnoreCase) != true ||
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

            if (!TryReadString(root, "type", out var type) ||
                !string.Equals(type, "invalid_request_error", StringComparison.Ordinal))
            {
                return false;
            }

            if (!root.TryGetProperty("code", out var code) ||
                code.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) ||
                code.ValueKind == JsonValueKind.String && code.GetString() is { Length: > 0 })
            {
                return false;
            }

            if (!TryReadString(root, "message", out var message))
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
