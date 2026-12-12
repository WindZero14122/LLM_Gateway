using System.Text.Json;

namespace LLMGateway.Server;

/// <summary>
/// Identifies whether a downstream Responses request is an automatic thread titling call emitted by Codex.
/// </summary>
internal static class CodexThreadTitleRequest
{
    private const string TurnMetadataKey = "x-codex-turn-metadata";
    private const string ThreadTitleSource = "thread_title";

    internal static bool IsThreadTitleRequest(string rawJson, string? requestMetadata = null)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return IsThreadTitleRequest(document.RootElement, requestMetadata);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsThreadTitleRequest(JsonElement root, string? requestMetadata)
    {
        string? bodySource = null;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("client_metadata", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty(TurnMetadataKey, out var encodedMetadata) &&
            encodedMetadata.ValueKind == JsonValueKind.String)
        {
            TryReadThreadSource(encodedMetadata.GetString(), out bodySource);
        }
        TryReadThreadSource(requestMetadata, out var headerSource);

        return string.Equals(bodySource, ThreadTitleSource, StringComparison.Ordinal) ||
               string.Equals(headerSource, ThreadTitleSource, StringComparison.Ordinal);
    }

    private static bool TryReadThreadSource(string? metadataJson, out string? source)
    {
        source = null;
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return false;
        }

        try
        {
            using var turnMetadata = JsonDocument.Parse(metadataJson);
            var turnRoot = turnMetadata.RootElement;
            if (turnRoot.ValueKind != JsonValueKind.Object ||
                !turnRoot.TryGetProperty("thread_source", out var sourceNode) ||
                sourceNode.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            source = sourceNode.GetString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
