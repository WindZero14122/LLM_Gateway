using System.Text.Json;

namespace LLMGateway.App;

internal sealed record OAuthQuotaEstimateWindow(
    decimal EstimatedCycleLimitCny,
    decimal ObservedPercentDelta,
    decimal GatewayCostCny,
    int UnknownAttemptCount,
    int SampleCount,
    DateTimeOffset ObservedFromUtc,
    DateTimeOffset ObservedToUtc,
    int? WindowMinutes,
    DateTimeOffset? ResetsAtUtc,
    string Confidence,
    string Quality,
    bool IsHistorical,
    IReadOnlyList<string> Warnings,
    int FullyPricedAttemptCount,
    int PartiallyPricedAttemptCount,
    int UnpricedAttemptCount,
    int UnattributedAttemptCount);

internal static class OAuthQuotaEstimateResponseParser
{
    internal static OAuthQuotaEstimateWindow? ParseWindow(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var estimated = ReadDecimal(element, "estimatedCycleLimitCny");
        var delta = ReadDecimal(element, "observedPercentDelta");
        var gatewayCost = ReadDecimal(element, "gatewayCostCny");
        var from = ReadDateTime(element, "observedFromUtc");
        var to = ReadDateTime(element, "observedToUtc");
        if (estimated is null || delta is null || gatewayCost is null || from is null || to is null)
        {
            return null;
        }

        var metadata = element.TryGetProperty("metadata", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : default;
        var hasMetadata = metadata.ValueKind == JsonValueKind.Object;
        var quality = (hasMetadata ? ReadString(metadata, "quality") : null) ??
                      ReadString(element, "quality");
        var isHistorical = (hasMetadata ? ReadBoolean(metadata, "isHistorical") : null) ??
                           ReadBoolean(element, "isHistorical") ??
                           false;
        var warnings = hasMetadata
            ? ReadStringArray(metadata, "warnings")
            : ReadStringArray(element, "warnings");
        var legacyLowerBound = ReadBoolean(element, "isLowerBound") ?? false;
        quality ??= legacyLowerBound ? "conservative" : "complete";
        var fullyPriced = hasMetadata ? ReadInt(metadata, "fullyPricedAttemptCount") : null;
        var partiallyPriced = hasMetadata ? ReadInt(metadata, "partiallyPricedAttemptCount") : null;
        var unpriced = hasMetadata ? ReadInt(metadata, "unpricedAttemptCount") : null;
        var unattributed = hasMetadata ? ReadInt(metadata, "unattributedAttemptCount") : null;

        return new(
            estimated.Value,
            delta.Value,
            gatewayCost.Value,
            ReadInt(element, "unknownAttemptCount") ?? 0,
            ReadInt(element, "sampleCount") ?? 0,
            from.Value,
            to.Value,
            ReadInt(element, "windowMinutes"),
            ReadDateTime(element, "resetsAtUtc"),
            ReadString(element, "confidence") ?? "低",
            quality,
            isHistorical,
            warnings,
            fullyPriced ?? 0,
            partiallyPriced ?? 0,
            unpriced ?? 0,
            unattributed ?? 0);
    }

    private static string? ReadString(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static decimal? ReadDecimal(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Number &&
           value.TryGetDecimal(out var result)
            ? result
            : null;

    private static int? ReadInt(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var result)
            ? result
            : null;

    private static bool? ReadBoolean(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static DateTimeOffset? ReadDateTime(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String &&
           value.TryGetDateTimeOffset(out var result)
            ? result
            : null;

    private static IReadOnlyList<string> ReadStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString())
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Cast<string>()
            .ToArray();
    }
}
