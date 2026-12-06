using System.Text.Json;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

/// <summary>
/// Shared SSE signal, terminal-event, and usage inspection helpers. Keeps each
/// protocol's own completion rules intact while avoiding duplicated JSON probing.
/// </summary>
internal static class OpenAiStreamSignals
{
    public static bool IsMeaningfulChatDelta(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return false;
            }

            if (!choices[0].TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return (delta.TryGetProperty("content", out var text) &&
                    text.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(text.GetString())) ||
                   (delta.TryGetProperty("tool_calls", out var calls) &&
                    calls.ValueKind == JsonValueKind.Array &&
                    calls.GetArrayLength() > 0);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    public static bool IsMeaningfulResponsesEvent(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("type", out var type) &&
                   type.ValueKind == JsonValueKind.String &&
                   type.GetString() is "response.output_text.delta" or "response.function_call_arguments.delta";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsTerminalChatEvent(string data)
    {
        if (data.Trim().Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(data);
            return HasChatFinishReason(document.RootElement, requireStringValue: false);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsResponsesTerminalType(string? eventType)
        => eventType is "response.completed" or "response.done" or "response.failed" or "response.incomplete";

    public static bool HasChatFinishReason(JsonElement root, bool requireStringValue)
        => root.ValueKind == JsonValueKind.Object &&
           root.TryGetProperty("choices", out var choices) &&
           choices.ValueKind == JsonValueKind.Array &&
           choices.EnumerateArray().Any(choice =>
               choice.ValueKind == JsonValueKind.Object &&
               choice.TryGetProperty("finish_reason", out var finishReason) &&
               (requireStringValue
                   ? finishReason.ValueKind == JsonValueKind.String
                   : finishReason.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined));

    public static bool IsRaceErrorEvent(ServerSentEvent item)
    {
        if (item.Event is "error" or "response.failed")
        {
            return true;
        }

        if (item.IsDone)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(item.Data);
            return document.RootElement.TryGetProperty("error", out var error) &&
                   error.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsRaceTerminalEvent(ServerSentEvent item)
    {
        if (item.IsDone || IsResponsesTerminalType(item.Event))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(item.Data);
            var root = document.RootElement;
            if (root.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String &&
                IsResponsesTerminalType(type.GetString()))
            {
                return true;
            }

            return HasChatFinishReason(root, requireStringValue: true);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static UsageTokens ParseAnthropicUsage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("usage", out var usage)
                ? AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage)
                : UsageTokens.Unknown;
        }
        catch (JsonException)
        {
            return UsageTokens.Unknown;
        }
    }

    public static UsageTokens ReadAnthropicStreamUsage(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("usage", out var usage))
            {
                return AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage);
            }

            if (root.TryGetProperty("message", out var message) &&
                message.TryGetProperty("usage", out usage))
            {
                return AnthropicMessagesProtocolAdapter.ParseAnthropicUsage(usage);
            }
        }
        catch (JsonException)
        {
        }

        return UsageTokens.Unknown;
    }
}
