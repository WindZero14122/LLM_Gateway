using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

/// <summary>Preserves Codex inter-agent messages without exporting encrypted payloads.</summary>
internal static class ResponsesAgentMessagePortability
{
    internal static string NormalizeRequest(
        string rawJson,
        bool preserveNativeAgentMessages = false)
    {
        if (JsonNode.Parse(rawJson) is not JsonObject request || request["input"] is not JsonArray input)
            return rawJson;

        var changed = false;
        for (var index = 0; index < input.Count; index++)
        {
            if (input[index] is not JsonObject item) continue;
            var type = ReadString(item, "type");
            if (type != "agent_message" || preserveNativeAgentMessages) continue;
            using var document = JsonDocument.Parse(item.ToJsonString());
            input[index] = TryCreatePortable(document.RootElement, $"input[{index}]")
                ?? throw OpaqueMessageNotPortable($"input[{index}].type");
            changed = true;
        }

        return changed ? request.ToJsonString() : rawJson;
    }

    internal static JsonObject? TryCreatePortable(JsonElement item, string parameter)
    {
        var author = ReadString(item, "author");
        var recipient = ReadString(item, "recipient");
        if (string.IsNullOrWhiteSpace(author) || string.IsNullOrWhiteSpace(recipient) ||
            !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0)
            throw InvalidMessage(parameter);

        var text = new StringBuilder();
        var encrypted = false;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) throw InvalidMessage(parameter);
            switch (ReadString(block, "type"))
            {
                case "input_text" when ReadString(block, "text") is { } value:
                    text.Append(value);
                    break;
                case "encrypted_content" when !string.IsNullOrEmpty(ReadString(block, "encrypted_content")):
                    encrypted = true;
                    break;
                default:
                    throw InvalidMessage(parameter);
            }
        }

        // A plaintext header preceding encrypted_content is not a fallback for
        // the encrypted task body. Use the existing bounded replay blocker.
        if (encrypted) return null;

        return new JsonObject
        {
            ["type"] = "message",
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "input_text",
                ["text"] = $"Agent message from {author} to {recipient}:\n{text}"
            })
        };
    }

    internal static bool HasEncryptedContent(JsonElement item)
        => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array &&
           content.EnumerateArray().Any(block => block.ValueKind == JsonValueKind.Object && ReadString(block, "type") == "encrypted_content");

    private static string? ReadString(JsonObject item, string key)
        => item[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? ReadString(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ProtocolAdapterException InvalidMessage(string parameter)
        => new("invalid_protocol_payload", "The Codex agent message must contain an author, recipient, and supported content blocks.", parameter);

    internal static ProtocolAdapterException OpaqueMessageNotPortable(string parameter)
        => new("opaque_agent_message_not_portable",
            "This Codex agent message contains encrypted content that only its original first-party route can read. Switch back to that route, or resend the agent task as plaintext for the selected model.",
            parameter, "agent_message");
}
