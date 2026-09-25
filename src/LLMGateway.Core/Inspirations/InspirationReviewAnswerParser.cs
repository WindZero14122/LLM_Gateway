using System.Text.Json;

namespace LLMGateway.Core.Inspirations;

public readonly record struct InspirationReviewAnswer(string Text, InspirationPriority? Priority);

public static class InspirationReviewAnswerParser
{
    public static InspirationReviewAnswer Parse(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var jsonText = answer.Trim();
        if (jsonText.StartsWith("```", StringComparison.Ordinal))
        {
            var newline = jsonText.IndexOf('\n');
            var endFence = jsonText.LastIndexOf("```", StringComparison.Ordinal);
            if (newline >= 0 && endFence > newline)
                jsonText = jsonText[(newline + 1)..endFence].Trim();
        }

        try
        {
            using var document = JsonDocument.Parse(jsonText);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(answer, null);

            var text = root.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.String
                ? review.GetString()
                : null;
            var priorityElement = root.TryGetProperty("priority", out var directPriority)
                ? directPriority
                : root.TryGetProperty("suggested_priority", out var legacyPriority)
                    ? legacyPriority
                    : default;
            var priority = ParsePriority(priorityElement);
            return new(text ?? answer, priority);
        }
        catch (JsonException)
        {
            return new(answer, null);
        }
    }

    private static InspirationPriority? ParsePriority(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String ||
            !Enum.TryParse<InspirationPriority>(element.GetString(), ignoreCase: true, out var parsed) ||
            !Enum.IsDefined(parsed))
            return null;

        return parsed;
    }
}
