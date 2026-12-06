using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.OAuth;

/// <summary>Applies the Codex OAuth Fast tier using the endpoint-compatible legacy service-tier alias.</summary>
public static class CodexFastModeRequest
{
    internal static (string Json, bool GatewayOverride) ForCaller(
        HttpContext context, string rawJson, bool gatewayFastMode)
    {
        // The authenticator sets this partition and synthetic Race contexts retain it.
        // Do not classify clients using caller-controlled headers.
        if (GatewayAuthenticationPartitionAccessor.Get(context)?.IsCodexClient != true)
            return (rawJson, gatewayFastMode);

        using var document = JsonDocument.Parse(rawJson);
        if (document.RootElement.TryGetProperty("service_tier", out var tier) &&
            tier.ValueKind == JsonValueKind.String &&
            string.Equals(tier.GetString(), "fast", StringComparison.Ordinal))
        {
            // This changes only the wire spelling of an explicitly selected Fast tier.
            return (Apply(rawJson, useFastMode: true), false);
        }

        return (rawJson, false);
    }

    public static string Apply(string rawJson, bool useFastMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        if (!useFastMode)
        {
            return rawJson;
        }

        var request = JsonNode.Parse(rawJson) as JsonObject
            ?? throw new JsonException("The Codex Responses request must be a JSON object.");
        var existingKeys = request
            .Select(static property => property.Key)
            .Where(static key => string.Equals(key, "service_tier", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var key in existingKeys)
        {
            request.Remove(key);
        }

        // The ChatGPT Codex OAuth endpoint currently rejects the newer "fast" spelling,
        // while OpenAI documents "priority" as an equivalent Fast-mode request value.
        request["service_tier"] = "priority";
        return request.ToJsonString();
    }
}
