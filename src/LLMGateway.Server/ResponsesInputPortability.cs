using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

/// <summary>Converts Gateway-owned compacted history to portable text and protects opaque native state.</summary>
internal static class ResponsesInputPortability
{
    internal static string NormalizeRequest(string rawJson, bool preserveNativeCompaction, bool stripNativeReasoning = false,
        bool stripOpaqueReasoning = false, Action<string>? observeCheckpoint = null)
    {
        if (JsonNode.Parse(rawJson) is not JsonObject request)
        {
            throw new ProtocolAdapterException("invalid_protocol_payload", "The Responses request must be a JSON object.");
        }

        if (request["input"] is not JsonArray input || !NormalizeInput(input, preserveNativeCompaction, stripNativeReasoning, stripOpaqueReasoning, observeCheckpoint))
        {
            return rawJson;
        }

        return request.ToJsonString();
    }

    internal static bool NormalizeInput(JsonArray input, bool preserveNativeCompaction, bool stripNativeReasoning = false,
        bool stripOpaqueReasoning = false, Action<string>? observeCheckpoint = null)
    {
        var changed = false;
        for (var index = 0; index < input.Count; index++)
        {
            if (input[index] is not JsonObject item)
            {
                continue;
            }

            var type = item["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var typeText)
                ? typeText
                : null;
            if (string.Equals(type, "reasoning", StringComparison.OrdinalIgnoreCase) &&
                (stripNativeReasoning || (stripOpaqueReasoning && item["encrypted_content"] is { } opaque &&
                 (opaque is not JsonValue text || !text.TryGetValue<string>(out var encrypted) || !string.IsNullOrEmpty(encrypted)))))
            {
                input.RemoveAt(index--);
                changed = true;
                continue;
            }

            if (!CodexCompactionText.IsCompactionItemType(type))
            {
                continue;
            }

            var encryptedContent = item["encrypted_content"] is JsonValue contentValue &&
                                   contentValue.TryGetValue<string>(out var value)
                ? value
                : null;
            if (CodexCompactionText.IsGatewayEnvelope(encryptedContent))
            {
                string replayText;
                try
                {
                    replayText = CodexCompactionText.ToReplayText(encryptedContent);
                }
                catch (FormatException)
                {
                    throw new ProtocolAdapterException(
                        "invalid_compaction_envelope",
                        "The Gateway compaction summary is malformed; restart the conversation or retry from its source model.",
                        "input");
                }

                observeCheckpoint?.Invoke(encryptedContent!);
                input[index] = new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "input_text", ["text"] = replayText }
                    }
                };
                changed = true;
                continue;
            }

            if (encryptedContent?.StartsWith(CodexCompactionText.StructuredEnvelopePrefix, StringComparison.Ordinal) == true)
            {
                throw new ProtocolAdapterException(
                    "invalid_compaction_envelope",
                    "The Gateway checkpoint is malformed; restart the conversation or switch back to its source model.",
                    "input");
            }

            if (!preserveNativeCompaction)
            {
                throw new ProtocolAdapterException(
                    "opaque_compaction_not_portable",
                    "This compacted history belongs to its source model and cannot be read by the selected model. Restart the conversation or switch back to the source model.",
                    "input");
            }
        }

        return changed;
    }
}
