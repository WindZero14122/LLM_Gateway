using System.Buffers;
using System.Text;
using System.Text.Json;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Normalizes request fields that the Codex Responses compatibility endpoint
/// does not accept while preserving the downstream Responses request shape.
/// </summary>
public static class CodexResponsesRequestNormalizer
{
    public static string Normalize(string rawJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);

        using var document = JsonDocument.Parse(rawJson);
        var rewritten = Rewrite(document.RootElement, null, false);
        return rewritten is { } utf8 ? Encoding.UTF8.GetString(utf8.Span) : rawJson;
    }

    internal static ReadOnlyMemory<byte> RewriteMappedRequest(JsonElement root, string upstreamModelId, bool useFastMode = false)
        => Rewrite(root, upstreamModelId, useFastMode)!.Value;

    private static ReadOnlyMemory<byte>? Rewrite(JsonElement root, string? upstreamModelId, bool useFastMode)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The Codex Responses request must be a JSON object.");
        }

        var hasChanges = upstreamModelId is not null || root.EnumerateObject().Any(static property =>
            string.Equals(property.Name, "max_output_tokens", StringComparison.OrdinalIgnoreCase));
        if (!hasChanges)
        {
            hasChanges = root.EnumerateObject().Any(static property =>
                string.Equals(property.Name, "input", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Array && InputNeedsNormalization(property.Value));
            if (!hasChanges)
            {
                return null;
            }
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            var foundModel = false;
            var propertyNames = useFastMode ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var property in root.EnumerateObject())
            {
                if (propertyNames is not null)
                {
                    // Fast Mode's JsonObject-based path rejects duplicate property names.
                    if (!propertyNames.Add(property.Name))
                        throw new ArgumentException("Duplicate property names are not supported in a Codex Fast Mode request.");
                    if (string.Equals(property.Name, "service_tier", StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (upstreamModelId is not null && property.NameEquals("model"))
                {
                    writer.WriteString("model", upstreamModelId);
                    foundModel = true;
                    continue;
                }

                if (string.Equals(property.Name, "max_output_tokens", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(property.Name, "input", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.Array && InputNeedsNormalization(property.Value))
                {
                    writer.WritePropertyName(property.Name);
                    WriteNormalizedInput(writer, property.Value);
                    continue;
                }

                property.WriteTo(writer);
            }

            if (upstreamModelId is not null && !foundModel)
                throw new JsonException("The OpenAI-compatible request is missing its required 'model' property.");

            if (useFastMode)
                writer.WriteString("service_tier", CodexFastModeRequest.UpstreamServiceTier);
            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    private static bool InputNeedsNormalization(JsonElement input)
    {
        foreach (var item in input.EnumerateArray())
        {
            if (TryGetSystemMessageRole(item, out _))
            {
                return true;
            }

            if (MessageItemNeedsNormalization(item, out _) || ToolItemNeedsNormalization(item, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteNormalizedInput(Utf8JsonWriter writer, JsonElement input)
    {
        writer.WriteStartArray();
        foreach (var item in input.EnumerateArray())
        {
            var changeRole = TryGetSystemMessageRole(item, out var roleProperty);
            var changeId = MessageItemNeedsNormalization(item, out var normalizedItemId) ||
                           ToolItemNeedsNormalization(item, out normalizedItemId);
            if (changeRole || changeId)
            {
                writer.WriteStartObject();
                var idWritten = false;
                foreach (var property in item.EnumerateObject())
                {
                    if (changeRole && property.Name == roleProperty.Name)
                        writer.WriteString(property.Name, "developer");
                    else if (changeId && string.Equals(property.Name, "id", StringComparison.OrdinalIgnoreCase))
                    {
                        writer.WriteString(property.Name, normalizedItemId);
                        idWritten = true;
                    }
                    else property.WriteTo(writer);
                }
                if (changeId && !idWritten) writer.WriteString("id", normalizedItemId);
                writer.WriteEndObject();
                continue;
            }

            item.WriteTo(writer);
        }

        writer.WriteEndArray();
    }

    // Only complete semantic messages have portable identities. References and
    // opaque native items must retain their original route-bound identity.
    private static bool MessageItemNeedsNormalization(JsonElement item, out string normalizedItemId)
    {
        normalizedItemId = string.Empty;
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String ||
            !item.TryGetProperty("content", out var content) ||
            content.ValueKind is not (JsonValueKind.Array or JsonValueKind.String) ||
            (item.TryGetProperty("type", out var type) &&
             (type.ValueKind != JsonValueKind.String || type.GetString() != "message")) ||
            !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
            return false;
        var originalId = id.GetString();
        if (string.IsNullOrWhiteSpace(originalId) || originalId.StartsWith("msg", StringComparison.Ordinal))
            return false;
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("message\0" + originalId));
        normalizedItemId = "msg_" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
        return true;
    }

    private static bool ToolItemNeedsNormalization(JsonElement item, out string normalizedItemId)
    {
        normalizedItemId = string.Empty;
        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? type = null;
        string? id = null;
        string? callId = null;

        foreach (var property in item.EnumerateObject())
        {
            if (string.Equals(property.Name, "type", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
            {
                type = property.Value.GetString();
            }
            else if (string.Equals(property.Name, "id", StringComparison.OrdinalIgnoreCase) &&
                     property.Value.ValueKind == JsonValueKind.String)
            {
                id = property.Value.GetString();
            }
            else if (string.Equals(property.Name, "call_id", StringComparison.OrdinalIgnoreCase) &&
                     property.Value.ValueKind == JsonValueKind.String)
            {
                callId = property.Value.GetString();
            }
        }

        if (string.Equals(type, "function_call", StringComparison.OrdinalIgnoreCase))
        {
            if (id is null || !id.StartsWith(ResponsesToolItemIdentity.FunctionCallPrefix, StringComparison.Ordinal))
            {
                normalizedItemId = ResponsesToolItemIdentity.NormalizeSuppliedItemId("function_call", id, callId);
                return true;
            }
        }
        else if (string.Equals(type, "custom_tool_call", StringComparison.OrdinalIgnoreCase))
        {
            if (id is null || !id.StartsWith(ResponsesToolItemIdentity.CustomToolCallPrefix, StringComparison.Ordinal))
            {
                normalizedItemId = ResponsesToolItemIdentity.NormalizeSuppliedItemId("custom_tool_call", id, callId);
                return true;
            }
        }

        return false;
    }

    private static bool TryGetSystemMessageRole(JsonElement item, out JsonProperty roleProperty)
    {
        roleProperty = default;
        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        JsonElement? type = null;
        var hasRole = false;
        foreach (var property in item.EnumerateObject())
        {
            if (string.Equals(property.Name, "type", StringComparison.OrdinalIgnoreCase))
            {
                type = property.Value;
            }
            else if (string.Equals(property.Name, "role", StringComparison.OrdinalIgnoreCase))
            {
                roleProperty = property;
                hasRole = true;
            }
        }

        if (!hasRole || roleProperty.Value.ValueKind != JsonValueKind.String ||
            !string.Equals(roleProperty.Value.GetString(), "system", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return type is null || (type.Value.ValueKind == JsonValueKind.String &&
            string.Equals(type.Value.GetString(), "message", StringComparison.OrdinalIgnoreCase));
    }
}
