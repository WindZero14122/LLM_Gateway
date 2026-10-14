using System.Text.Json;

namespace LLMGateway.Server;

/// <summary>Extracts a bounded, stable request identity for first-party Codex calls.</summary>
internal static class CodexSessionIdentity
{
    private const int MaxIdentityLength = 512;
    private static readonly string[] HeaderNames = ["session_id", "sessionId", "x-session-id", "x-conversation-id"];
    private static readonly string[] BodyNames = ["session_id", "sessionId", "conversation_id", "conversationId"];

    public static string? Extract(HttpContext context, string rawJson)
    {
        ArgumentNullException.ThrowIfNull(context);

        foreach (var headerName in HeaderNames)
        {
            if (context.Request.Headers.TryGetValue(headerName, out var values))
            {
                foreach (var value in values)
                {
                    if (TryNormalize(value, out var identity))
                    {
                        return identity;
                    }
                }
            }
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (TryReadBodyIdentity(root, BodyNames, out var identity) ||
                (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
                 TryReadBodyIdentity(metadata, BodyNames, out identity)))
            {
                return identity;
            }

            // A cache key is a suitable stable session partition when a client
            // supplies no session identity of its own.
            if (root.TryGetProperty("prompt_cache_key", out var cacheKey) && cacheKey.ValueKind == JsonValueKind.String &&
                TryNormalize(cacheKey.GetString(), out identity))
            {
                return identity;
            }
        }
        catch (JsonException)
        {
            // The request endpoint reports malformed JSON through its normal error path.
        }

        return null;
    }

    private static bool TryReadBodyIdentity(JsonElement source, IEnumerable<string> names, out string identity)
    {
        foreach (var name in names)
        {
            if (source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                TryNormalize(value.GetString(), out identity))
            {
                return true;
            }
        }

        identity = string.Empty;
        return false;
    }

    private static bool TryNormalize(string? value, out string identity)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxIdentityLength || trimmed.Any(char.IsControl))
        {
            identity = string.Empty;
            return false;
        }

        identity = trimmed;
        return true;
    }
}
