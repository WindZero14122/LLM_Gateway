using System.Text.Encodings.Web;
using System.Text.Json;

namespace LLMGateway.App;

/// <summary>Formats captured JSON for readable display without changing the captured payload.</summary>
internal static class ModelTestPayloadFormatter
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string FormatForDisplay(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return payload;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return JsonSerializer.Serialize(document.RootElement, IndentedJsonOptions);
        }
        catch (JsonException)
        {
            // Keep plain text and malformed JSON intact; the read-only TextBox
            // still soft-wraps those payloads to the available width.
            return payload;
        }
    }
}
