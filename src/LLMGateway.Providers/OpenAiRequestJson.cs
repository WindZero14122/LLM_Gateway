using System.Text;
using System.Text.Json;

namespace LLMGateway.Providers;

/// <summary>Transparent JSON operations required by a fixed model mapping.</summary>
public static class OpenAiRequestJson
{
    /// <summary>
    /// Rewrites only the top-level model property. The remaining request JSON
    /// is emitted with its original property order and values intact.
    /// </summary>
    public static string ReplaceModelId(string rawJson, string upstreamModelId)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            throw new ArgumentException("A request body is required.", nameof(rawJson));
        }

        if (string.IsNullOrWhiteSpace(upstreamModelId))
        {
            throw new ArgumentException("An upstream model id is required.", nameof(upstreamModelId));
        }

        using var document = JsonDocument.Parse(rawJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("An OpenAI-compatible request body must be a JSON object.");
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            var foundModel = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (property.NameEquals("model"))
                {
                    writer.WriteStringValue(upstreamModelId);
                    foundModel = true;
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
            writer.Flush();
            if (!foundModel)
            {
                throw new JsonException("The OpenAI-compatible request is missing its required 'model' property.");
            }
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    public static bool IsStreamingRequest(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        using var document = JsonDocument.Parse(rawJson);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("stream", out var stream)
            && stream.ValueKind is JsonValueKind.True;
    }

    public static string GetRequiredModelId(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("model", out var model) ||
            model.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(model.GetString()))
        {
            throw new JsonException("The OpenAI-compatible request is missing its required string 'model' property.");
        }

        return model.GetString()!;
    }
}
