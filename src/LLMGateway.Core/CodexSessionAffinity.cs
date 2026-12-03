using System.Text.Json;

namespace LLMGateway.Core;

/// <summary>Reads stable client identity without conflating per-turn request IDs with sessions.</summary>
public static class CodexSessionAffinity
{
    public static string? Resolve(string rawJson, Func<string, string?>? header = null)
    {
        foreach (var name in new[] { "session-id", "session_id", "sessionId", "x-session-id", "x-conversation-id" })
        {
            if (Clean(header?.Invoke(name)) is { } value) return value;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return Resolve(document.RootElement, header);
        }
        catch (JsonException) { return null; }
    }

    public static string? Resolve(JsonElement root, Func<string, string?>? header = null)
    {
        foreach (var name in new[] { "session-id", "session_id", "sessionId", "x-session-id", "x-conversation-id" })
        {
            if (Clean(header?.Invoke(name)) is { } value) return value;
        }

        if (root.ValueKind != JsonValueKind.Object) return null;
            foreach (var container in new[] { root, Object(root, "client_metadata"), Object(root, "metadata") })
            {
                foreach (var name in new[] { "session_id", "sessionId", "conversation_id", "conversationId" })
                    if (Read(container, name) is { } value) return value;
            }
            foreach (var name in new[] { "thread-id", "thread_id", "x-thread-id" })
                if (Clean(header?.Invoke(name)) is { } value) return value;
            foreach (var container in new[] { root, Object(root, "client_metadata"), Object(root, "metadata") })
                foreach (var name in new[] { "thread_id", "threadId" })
                    if (Read(container, name) is { } value) return value;
            return Read(root, "prompt_cache_key");
    }

    private static JsonElement Object(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : default;

    private static string? Read(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? Clean(value.GetString()) : null;

    private static string? Clean(string? value)
    {
        if (value is null || value.Any(char.IsControl)) return null;
        var trimmed = value.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > 512 ? null : trimmed;
    }
}
