using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LLMGateway.Providers.Antigravity;

/// <summary>Classifies Antigravity upstream failures without exposing upstream text.</summary>
public enum AntigravityFailureKind
{
    Unknown,
    RateLimited,
    QuotaExhausted,
    CapacityExhausted
}

/// <summary>Safe, structured details derived from an Antigravity error response.</summary>
public sealed record AntigravityFailureInfo(
    AntigravityFailureKind Kind,
    int StatusCode,
    string? UpstreamStatus,
    TimeSpan? RetryAfter,
    bool HasQuotaFailure)
{
    public bool IsRetryableRateLimit
        => Kind is AntigravityFailureKind.RateLimited or AntigravityFailureKind.CapacityExhausted;
}

/// <summary>Parses only documented error envelopes and retry metadata; it never returns upstream messages.</summary>
public static class AntigravityUpstreamErrorParser
{
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromDays(1);

    public static AntigravityFailureInfo Parse(HttpResponseMessage response, string? body)
    {
        ArgumentNullException.ThrowIfNull(response);

        var headerRetryAfter = ReadRetryAfter(response.Headers.RetryAfter);
        var bodyStatus = (string?)null;
        var bodyRetryAfter = (TimeSpan?)null;
        var hasQuotaFailure = false;
        var hasExplicitQuotaExhaustion = false;

        if (!string.IsNullOrWhiteSpace(body) && body.Length <= 256 * 1024)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.Object)
                {
                    bodyStatus = ReadSafeStatus(error);
                    if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var detail in details.EnumerateArray().Take(32))
                        {
                            if (detail.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            var detailType = ReadString(detail, "@type");
                            if (ContainsMarker(detailType, "QuotaExhausted") ||
                                detail.TryGetProperty("quotaExhausted", out var quotaExhausted) &&
                                quotaExhausted.ValueKind == JsonValueKind.True)
                            {
                                hasExplicitQuotaExhaustion = true;
                            }

                            if (ContainsMarker(detailType, "QuotaFailure"))
                            {
                                hasQuotaFailure = true;
                            }

                            if (ContainsMarker(detailType, "RetryInfo") &&
                                detail.TryGetProperty("retryDelay", out var retryDelay) &&
                                retryDelay.ValueKind == JsonValueKind.String)
                            {
                                bodyRetryAfter = Later(bodyRetryAfter, ParseDuration(retryDelay.GetString()));
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Unknown or malformed bodies stay classified as Unknown.
            }
        }

        var retryAfter = Normalize(Later(headerRetryAfter, bodyRetryAfter));
        var kind = hasExplicitQuotaExhaustion
            ? AntigravityFailureKind.QuotaExhausted
            : IsCapacityStatus(bodyStatus)
                ? AntigravityFailureKind.CapacityExhausted
                : response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
                  string.Equals(bodyStatus, "RESOURCE_EXHAUSTED", StringComparison.Ordinal)
                    ? AntigravityFailureKind.RateLimited
                    : AntigravityFailureKind.Unknown;

        return new AntigravityFailureInfo(
            kind,
            (int)response.StatusCode,
            bodyStatus,
            retryAfter,
            hasQuotaFailure);
    }

    private static TimeSpan? ReadRetryAfter(RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter?.Delta is { } delta)
        {
            return delta > TimeSpan.Zero ? delta : null;
        }

        if (retryAfter?.Date is { } date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : null;
        }

        return null;
    }

    private static TimeSpan? ParseDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (text.EndsWith('s') || text.EndsWith('S'))
        {
            text = text[..^1];
        }

        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) &&
               seconds > 0
            ? TimeSpan.FromSeconds((double)seconds)
            : null;
    }

    private static TimeSpan? Later(TimeSpan? left, TimeSpan? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        return left.Value >= right.Value ? left : right;
    }

    private static TimeSpan? Normalize(TimeSpan? value)
    {
        if (value is null || value.Value <= TimeSpan.Zero)
        {
            return null;
        }

        return value.Value > MaxRetryAfter ? MaxRetryAfter : value;
    }

    private static bool IsCapacityStatus(string? status)
        => status is "MODEL_CAPACITY_EXHAUSTED" or "OVERLOADED" or "UNAVAILABLE";

    private static bool ContainsMarker(string? value, string marker)
        => value?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true;

    private static string? ReadSafeStatus(JsonElement error)
    {
        var candidate = ReadString(error, "status");
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 80)
        {
            return null;
        }

        foreach (var character in candidate)
        {
            if (character is not (>= 'A' and <= 'Z') and not (>= '0' and <= '9') and not '_')
            {
                return null;
            }
        }

        return candidate;
    }

    private static string? ReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
