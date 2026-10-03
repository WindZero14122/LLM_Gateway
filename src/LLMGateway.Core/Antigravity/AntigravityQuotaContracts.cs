using System.Text.Json.Serialization;
using LLMGateway.Core.Quota;

namespace LLMGateway.Core.Antigravity;

/// <summary>The supported source of an Antigravity quota observation.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AntigravityQuotaSource
{
    OfficialCli
}

/// <summary>
/// The official CLI report currently has no account identity suitable for
/// binding to the gateway OAuth account. Keep this explicit so the UI never
/// presents the CLI account as the stored gateway account.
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
    IReadOnlyList<AntigravityQuotaBucket> Buckets);

/// <summary>A single dynamic quota window returned by the CLI report.</summary>
public sealed record AntigravityQuotaBucket(
    string BucketId,
    string DisplayName,
    decimal? RemainingFraction,
    DateTimeOffset? ResetsAtUtc,
    string? ResetDescription,
    bool Disabled,
    string? Window)
{
    public decimal? GetRemainingPercent()
        => RemainingFraction is { } fraction && fraction is >= 0m and <= 1m
            ? decimal.Round(fraction * 100m, 1, MidpointRounding.ToEven)
            : null;

    public decimal? GetUsedPercent()
        => GetRemainingPercent() is { } remaining
            ? decimal.Round(100m - remaining, 1, MidpointRounding.ToEven)
            : null;

    public double? GetRemainingSweepFraction()
        => RemainingFraction is { } fraction && fraction is >= 0m and <= 1m
            ? Math.Clamp((double)fraction, 0d, 1d)
            : null;

    public QuotaRingState GetRemainingRingState()
        => GetRemainingPercent() switch
        {
            > 50m => QuotaRingState.Green,
            > 20m => QuotaRingState.Yellow,
            { } => QuotaRingState.Red,
            _ => QuotaRingState.Unknown
        };
}

public static class AntigravityQuotaSettingKeys
{
    public const string Enabled = "Antigravity.Quota.Enabled";
    public const string CliPath = "Antigravity.Quota.CliPath";
}
