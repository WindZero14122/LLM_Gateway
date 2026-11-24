using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Antigravity;

namespace LLMGateway.Providers.Antigravity;

internal static class AntigravityQuotaSummaryParser
{
    public static AntigravityQuotaSnapshot Parse(string json, string? accountDisplayName, DateTimeOffset fetchedAtUtc)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || HasErrorCode(root))
                throw InvalidSummary();

            var payload = GetObject(root, "response") ?? GetObject(root, "summary") ?? root;
            if (HasErrorCode(payload)) throw InvalidSummary();
            var groupsElement = GetArray(payload, "groups");
            if (groupsElement is null) throw InvalidSummary();

            var groups = new List<AntigravityQuotaGroup>();
            foreach (var groupElement in groupsElement.Value.EnumerateArray())
            {
                if (groupElement.ValueKind != JsonValueKind.Object) continue;
                var bucketsElement = GetArray(groupElement, "buckets");
                if (bucketsElement is null) continue;

                var buckets = bucketsElement.Value.EnumerateArray()
                    .Select(ParseBucket)
                    .Where(static bucket => bucket is not null)
                    .Cast<AntigravityQuotaBucket>()
                    .ToArray();
                if (buckets.Length == 0) continue;

                var displayName = ReadString(groupElement, "displayName") ?? ReadString(groupElement, "name") ?? "Quota";
                var sourceGroupId = ReadString(groupElement, "groupId") ?? ReadString(groupElement, "id");
                var family = AntigravityModelFamily.FromGroupName(ReadString(groupElement, "modelFamily") ?? displayName)
                    ?? AntigravityModelFamily.FromGroupName(sourceGroupId ?? string.Empty);
                var id = family ?? CreateUnknownGroupId(sourceGroupId, buckets);
                groups.Add(new AntigravityQuotaGroup(
                    id,
                    displayName,
                    ReadString(groupElement, "description"),
                    buckets,
                    family,
                    sourceGroupId));
            }

            if (groups.Count == 0) throw InvalidSummary();
            return new AntigravityQuotaSnapshot(
                fetchedAtUtc,
                AntigravityQuotaSource.OAuth,
                AntigravityQuotaIdentityStatus.Verified,
                accountDisplayName,
                ReadString(payload, "planType"),
                ReadString(payload, "description") ?? ReadString(root, "description"),
                groups);
        }
        catch (JsonException exception)
        {
            throw new AntigravityQuotaSummaryException("antigravity_quota_summary_invalid", "Antigravity returned an invalid quota summary.", exception);
        }
    }

    private static AntigravityQuotaBucket? ParseBucket(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var id = ReadString(element, "bucketId") ?? ReadString(element, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var remaining = ReadDecimal(element, "remainingFraction") ?? ReadNestedRemaining(element);
        var resetText = ReadString(element, "resetTime");
        DateTimeOffset? resetAt = DateTimeOffset.TryParse(
            resetText,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsedReset)
                ? parsedReset
                : null;
        return new AntigravityQuotaBucket(
            id,
            ReadString(element, "displayName") ?? ReadString(element, "name") ?? id,
            remaining,
            resetAt,
            ReadString(element, "description"),
            ReadBoolean(element, "disabled"),
            ReadString(element, "window"));
    }

    private static decimal? ReadNestedRemaining(JsonElement element)
    {
        var remaining = GetObject(element, "remaining");
        if (remaining is null) return null;
        var direct = ReadDecimal(remaining.Value, "remainingFraction");
        if (direct is not null) return direct;
        return string.Equals(ReadString(remaining.Value, "case"), "remainingFraction", StringComparison.Ordinal)
            ? ReadDecimal(remaining.Value, "value")
            : null;
    }

    private static bool HasErrorCode(JsonElement element)
    {
        if (!element.TryGetProperty("code", out var code) || code.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;
        return code.ValueKind switch
        {
            JsonValueKind.Number when code.TryGetInt64(out var numeric) => numeric != 0,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(code.GetString()) &&
                                    !string.Equals(code.GetString(), "0", StringComparison.Ordinal) &&
                                    !string.Equals(code.GetString(), "OK", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private static string CreateUnknownGroupId(string? sourceGroupId, IReadOnlyList<AntigravityQuotaBucket> buckets)
    {
        var input = (sourceGroupId ?? string.Empty) + "\n" +
                    string.Join('\n', buckets.Select(static bucket => bucket.BucketId).Order(StringComparer.Ordinal));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        return "unknown-" + hash[..16];
    }

    private static JsonElement? GetObject(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    private static JsonElement? GetArray(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value
            : null;

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static decimal? ReadDecimal(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
            ? number
            : null;

    private static bool ReadBoolean(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static AntigravityQuotaSummaryException InvalidSummary()
        => new("antigravity_quota_summary_invalid", "Antigravity returned an invalid quota summary.");
}

public sealed class AntigravityQuotaSummaryException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}
