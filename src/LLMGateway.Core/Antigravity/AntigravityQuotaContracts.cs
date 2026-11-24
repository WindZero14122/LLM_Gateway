using System.Text.Json.Serialization;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Quota;

namespace LLMGateway.Core.Antigravity;

/// <summary>The source of an Antigravity quota observation.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AntigravityQuotaSource
{
    OAuth,
    OfficialCli
}

/// <summary>
/// CLI-reported identity cannot be bound to the saved OAuth account. OAuth
/// observations are marked verified only after the gateway matches the
/// credential lease to its persisted SubjectId.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AntigravityQuotaIdentityStatus
{
    Unverified,
    Verified
}

/// <summary>
/// A read-only Antigravity quota observation. This is display data only and
/// must not be used for routing, authentication, or provider enablement.
/// </summary>
public sealed record AntigravityQuotaSnapshot(
    DateTimeOffset FetchedAtUtc,
    AntigravityQuotaSource Source,
    AntigravityQuotaIdentityStatus IdentityStatus,
    string? AccountDisplayName,
    string? PlanType,
    string? Description,
    IReadOnlyList<AntigravityQuotaGroup> Groups)
{
    public bool HasKnownQuota()
        => Groups.Any(group => group.Buckets.Any(bucket => bucket.GetRemainingPercent() is not null));
}

/// <summary>A model-family or service-returned quota group.</summary>
public sealed record AntigravityQuotaGroup(
    string Id,
    string DisplayName,
    string? Description,
    IReadOnlyList<AntigravityQuotaBucket> Buckets,
    string? ModelFamily = null,
    string? SourceGroupId = null);

/// <summary>A single dynamic quota window returned by the CLI report.</summary>
public sealed record AntigravityQuotaBucket(
    string BucketId,
    string DisplayName,
    decimal? RemainingFraction,
    DateTimeOffset? ResetsAtUtc,
    string? ResetDescription,
    bool Disabled,
    string? Window,
    decimal? EstimatedAmountCny = null,
    string? EstimateStatus = null,
    string? EstimateReference = null,
    OAuthQuotaEstimateMetadata? EstimateMetadata = null)
{
    public decimal? GetRemainingPercent()
        => !Disabled && RemainingFraction is { } fraction && fraction is >= 0m and <= 1m
            ? decimal.Round(fraction * 100m, 1, MidpointRounding.ToEven)
            : null;

    public decimal? GetExactRemainingPercent()
        => !Disabled && RemainingFraction is { } fraction && fraction is >= 0m and <= 1m
            ? fraction * 100m
            : null;

    public decimal? GetUsedPercent()
        => GetRemainingPercent() is { } remaining
            ? decimal.Round(100m - remaining, 1, MidpointRounding.ToEven)
            : null;

    public decimal? GetExactUsedPercent()
        => GetExactRemainingPercent() is { } remaining
            ? 100m - remaining
            : null;

    public double? GetRemainingSweepFraction()
        => !Disabled && RemainingFraction is { } fraction && fraction is >= 0m and <= 1m
            ? Math.Clamp((double)fraction, 0d, 1d)
            : null;

    public int? GetWindowMinutes()
    {
        if (Disabled) return null;
        var value = string.Join(' ', new[] { BucketId, DisplayName, Window }.Where(static part => !string.IsNullOrWhiteSpace(part)))
            .ToLowerInvariant()
            .Replace('_', '-')
            .Replace(" ", "-");
        if (System.Text.RegularExpressions.Regex.IsMatch(value, @"(?:^|-)(?:5h|5-hour|5-hours|five-hour|five-hours|session)(?:-|$)")) return 300;
        if (System.Text.RegularExpressions.Regex.IsMatch(value, @"(?:^|-)(?:week|weekly)(?:-|$)")) return 10_080;
        return null;
    }

    public QuotaRingState GetRemainingRingState()
        => GetRemainingPercent() switch
        {
            > 50m => QuotaRingState.Green,
            > 20m => QuotaRingState.Yellow,
            { } => QuotaRingState.Red,
            _ => QuotaRingState.Unknown
        };
}

public sealed record AntigravityQuotaBucketEstimate(
    string BucketId,
    decimal? AmountCny,
    string Status,
    string? Reference,
    OAuthQuotaEstimateMetadata? Metadata = null);

public interface IAntigravityOAuthQuotaHistoryStore
{
    Task RecordAsync(string providerId, string accountId, string accountScopeKey, AntigravityQuotaSnapshot snapshot, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AntigravityQuotaSnapshot>> GetAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default);

    Task<AntigravityQuotaSnapshot?> GetLatestAsync(string providerId, string accountId, string accountScopeKey, CancellationToken cancellationToken = default);
}

public static class AntigravityModelFamily
{
    public const string Gemini = "gemini";
    public const string ClaudeGpt = "claude-gpt";

    public static string? FromGroupName(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;
        var normalized = string.Concat(displayName.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        if (normalized.StartsWith("gemini", StringComparison.Ordinal)) return Gemini;
        if (normalized.StartsWith("claude", StringComparison.Ordinal) ||
            normalized.StartsWith("gpt", StringComparison.Ordinal)) return ClaudeGpt;
        return normalized switch
        {
            "gemini" or "geminimodels" => Gemini,
            "claude" or "claudemodels" or "gpt" or "gptmodels" or "claudegpt" or "claudeandgpt" => ClaudeGpt,
            _ => null
        };
    }

    public static string? FromModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var normalized = modelId.Trim().ToLowerInvariant();
        if (normalized.StartsWith("models/", StringComparison.Ordinal)) normalized = normalized[7..];
        if (normalized.StartsWith("gemini-", StringComparison.Ordinal) || normalized == "gemini") return Gemini;
        if (normalized.StartsWith("claude-", StringComparison.Ordinal) ||
            normalized.StartsWith("gpt-", StringComparison.Ordinal) ||
            normalized.StartsWith("gpt/", StringComparison.Ordinal)) return ClaudeGpt;
        return null;
    }
}

public static class AntigravityQuotaSettingKeys
{
    public const string Enabled = "Antigravity.Quota.Enabled";
    public const string CliPath = "Antigravity.Quota.CliPath";
}
