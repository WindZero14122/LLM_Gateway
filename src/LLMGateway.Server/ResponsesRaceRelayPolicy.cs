using System.Text.Json;

namespace LLMGateway.Server;

internal static class ResponsesRaceRelayPolicy
{
    internal static bool ContainsEncryptedAgentMessage(string rawResponsesJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawResponsesJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("input", out var input) &&
                   input.ValueKind == JsonValueKind.Array &&
                   input.EnumerateArray().Any(item =>
                       item.ValueKind == JsonValueKind.Object &&
                       item.TryGetProperty("type", out var type) &&
                       type.ValueKind == JsonValueKind.String &&
                       type.GetString() == "agent_message" &&
                       ResponsesAgentMessagePortability.HasEncryptedContent(item));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
