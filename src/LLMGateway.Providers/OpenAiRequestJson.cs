using System.Buffers;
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
        return Encoding.UTF8.GetString(ReplaceModelIdUtf8(document.RootElement, upstreamModelId).Span);
    }

    /// <summary>Rewrites the model field directly to UTF-8 for the upstream HTTP content.</summary>
    public static ReadOnlyMemory<byte> ReplaceModelIdUtf8(
        JsonElement root,
        string upstreamModelId,
        bool matchModelNameIgnoringCase = false)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("An OpenAI-compatible request body must be a JSON object.");
        }
        if (string.IsNullOrWhiteSpace(upstreamModelId))
        {
            throw new ArgumentException("An upstream model id is required.", nameof(upstreamModelId));
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            var foundModel = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("model") || (matchModelNameIgnoringCase &&
                        string.Equals(property.Name, "model", StringComparison.OrdinalIgnoreCase)))
                {
                    writer.WriteString("model", upstreamModelId);
                    foundModel = true;
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
            writer.Flush();
            if (!foundModel)
            {
                throw new JsonException("The OpenAI-compatible request is missing its required 'model' property.");
            }
        }

        return buffer.WrittenMemory;
    }

    public static bool IsStreamingRequest(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        using var document = JsonDocument.Parse(rawJson);
        return IsStreamingRequest(document.RootElement);
    }

    public static bool IsStreamingRequest(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty("stream", out var stream)
           && stream.ValueKind is JsonValueKind.True;

    public static string GetRequiredModelId(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);
        return GetRequiredModelId(document.RootElement);
    }

    public static string GetRequiredModelId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("model", out var model) ||
            model.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(model.GetString()))
        {
            throw new JsonException("The OpenAI-compatible request is missing its required string 'model' property.");
        }

        return model.GetString()!;
    }
}
