using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.OAuth;

/// <summary>Applies a per-model Codex OAuth fast-tier override to a Responses request.</summary>
public static class CodexFastModeRequest
{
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

        request["service_tier"] = "fast";
        return request.ToJsonString();
    }
}
