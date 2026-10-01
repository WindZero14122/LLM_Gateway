using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.Compatibility;

/// <summary>
/// Removes Codex-only metadata from Responses input items before they are sent
/// to strict Responses providers such as SenseNova.
/// </summary>
public static class SenseNovaResponsesRequestNormalizer
{
    private const string CodexPrivateInputField = "internal_chat_message_metadata_passthrough";

    /// <summary>
    /// Removes <c>internal_chat_message_metadata_passthrough</c> from each
    /// object directly contained in the top-level <c>input</c> array.
    /// Other fields and nested user/tool JSON are preserved.
    /// </summary>
    public static string Normalize(string rawJson)
    {
        ArgumentNullException.ThrowIfNull(rawJson);

        var root = JsonNode.Parse(rawJson);
        if (root is not JsonObject request || request["input"] is not JsonArray input)
        {
            return rawJson;
        }

        var changed = false;
        foreach (var item in input)
        {
            if (item is JsonObject inputItem && inputItem.Remove(CodexPrivateInputField))
            {
                changed = true;
            }
        }

        return changed ? root.ToJsonString() : rawJson;
    }
}
