using System.Text;
using System.Text.Json;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Removes request parameters that the Codex Responses compatibility endpoint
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

        if (!document.RootElement.EnumerateObject().Any(static property =>
                string.Equals(property.Name, "max_output_tokens", StringComparison.OrdinalIgnoreCase)))
        {
            return rawJson;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "max_output_tokens", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
