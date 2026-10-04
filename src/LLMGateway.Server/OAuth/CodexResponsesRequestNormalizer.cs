using System.Text;
using System.Text.Json;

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
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The Codex Responses request must be a JSON object.");
        }

        var root = document.RootElement;
        var hasChanges = root.EnumerateObject().Any(static property =>
            string.Equals(property.Name, "max_output_tokens", StringComparison.OrdinalIgnoreCase));
        if (!hasChanges)
        {
            hasChanges = root.EnumerateObject().Any(static property =>
                string.Equals(property.Name, "input", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Array && InputContainsSystemMessage(property.Value));
            if (!hasChanges)
            {
                return rawJson;
            }
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, "max_output_tokens", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(property.Name, "input", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.Array && InputContainsSystemMessage(property.Value))
                {
                    writer.WritePropertyName(property.Name);
                    WriteNormalizedInput(writer, property.Value);
                    continue;
                }

                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static bool InputContainsSystemMessage(JsonElement input)
    {
        foreach (var item in input.EnumerateArray())
        {
            if (TryGetSystemMessageRole(item, out _))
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
            if (!TryGetSystemMessageRole(item, out var roleProperty))
            {
                item.WriteTo(writer);
                continue;
            }

            writer.WriteStartObject();
            foreach (var property in item.EnumerateObject())
            {
                if (string.Equals(property.Name, roleProperty.Name, StringComparison.Ordinal))
                {
                    writer.WriteString(property.Name, "developer");
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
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
