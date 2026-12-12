using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.OAuth;

/// <summary>Applies the Codex OAuth Fast tier using the endpoint-compatible legacy service-tier alias.</summary>
public static class CodexFastModeRequest
{
    internal const string UpstreamServiceTier = "priority";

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
        request["service_tier"] = UpstreamServiceTier;
        return request.ToJsonString();
    }
}
