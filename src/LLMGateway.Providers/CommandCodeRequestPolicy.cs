using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using System.Text.RegularExpressions;
using System.Net.Sockets;
using System.Security.Authentication;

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

    public static bool IsRetryableCompactionServerStatus(int statusCode)
        => statusCode is 500 or 502 or 503 or 504;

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

    internal static bool IsDeepSeekV41Flash(string? upstreamModelId)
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

    // Only used for failures from SendAsync before any response headers are returned.
    // Unknown send failures get one recovery attempt; known transient failures use
    // the existing total retry budget. Never infer retryability from error text.
    public static bool ShouldRetryTransport(Exception exception, int attemptIndex)
    {
        if (attemptIndex < 1 || attemptIndex > MaxRetries ||
            exception is not (HttpRequestException or HttpIOException)) return false;

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException or ArgumentException or InvalidOperationException ||
                current is HttpRequestException { StatusCode: not null }) return false;
            if (ReadHttpError(current) is { } error && error is not
                (HttpRequestError.Unknown or HttpRequestError.ConnectionError or
                    HttpRequestError.SecureConnectionError or HttpRequestError.ResponseEnded) &&
                !(error == HttpRequestError.SecureConnectionError && HasTransientTlsSocketEvidence(exception))) return false;
        }

        var reason = GetTransportFailureReason(exception);
        return reason is "ResponseEnded" or "ConnectionError" or
            "Socket_ConnectionReset" or "Socket_ConnectionAborted" or "Socket_TimedOut" or
            "Socket_NetworkReset" or "Socket_TryAgain" ||
            reason == "SecureConnectionError" && attemptIndex == 1 &&
                IsRecoverableTlsHandshakeFailure(exception) ||
            reason == "Unknown" && attemptIndex == 1;
    }

    public static string GetTransportFailureReason(Exception exception)
    {
        HttpRequestError? httpError = null;
        SocketError? socketError = null;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException) return "cancelled";
            if (current is AuthenticationException) return "SecureConnectionError";
            if (ReadHttpError(current) is { } error &&
                (httpError is null or HttpRequestError.Unknown)) httpError = error;
            if (current is SocketException socket) socketError = socket.SocketErrorCode;
        }

        // Keep a typed HTTP failure authoritative; inspect wrapped socket errors
        // when HttpClient only supplies Unknown. Persist enums, never messages.
        if (httpError is not null and not HttpRequestError.Unknown) return httpError.Value.ToString();
        if (socketError is { } code) return "Socket_" + code;
        return httpError?.ToString() ?? exception.GetType().Name;
    }

    private static bool HasTransientTlsSocketEvidence(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket && socket.SocketErrorCode is
                SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TimedOut or
                SocketError.NetworkReset or SocketError.TryAgain)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRecoverableTlsHandshakeFailure(Exception exception)
    {
        if (HasTransientTlsSocketEvidence(exception)) return true;

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException or IOException) return false;
        }

        // A typed handshake failure without deeper evidence gets one pre-header
        // recovery attempt. Explicit authentication and I/O failures without
        // transient socket evidence stay non-retryable.
        return true;
    }

    private static HttpRequestError? ReadHttpError(Exception exception) => exception switch
    {
        HttpRequestException request => request.HttpRequestError,
        HttpIOException io => io.HttpRequestError,
        _ => null
    };
}
