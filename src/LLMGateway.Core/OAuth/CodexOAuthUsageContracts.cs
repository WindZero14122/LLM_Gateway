namespace LLMGateway.Core;

/// <summary>
/// A read-only quota snapshot returned for a Codex OAuth account. This data is
/// for the desktop quota-reference display only; it must not be used for
/// routing, authentication, provider enablement, or request rejection.
/// </summary>
public sealed record CodexOAuthUsageSnapshot(
    DateTimeOffset FetchedAtUtc,
    string? LimitId,
    string? PlanType,
    CodexOAuthUsageWindow? Primary,
    CodexOAuthUsageWindow? Secondary,
    CodexOAuthCreditsSnapshot? Credits);

/// <summary>One server-reported Codex rate-limit window.</summary>
public sealed record CodexOAuthUsageWindow(
    decimal? UsedPercent,
    int? WindowMinutes,
    DateTimeOffset? ResetsAtUtc)
{
    public decimal? RemainingPercent => UsedPercent is { } used
        ? Math.Clamp(100m - used, 0m, 100m)
        : null;
}

/// <summary>Optional purchased-credit information returned with Codex limits.</summary>
public sealed record CodexOAuthCreditsSnapshot(
    bool HasCredits,
    bool Unlimited,
    string? Balance);
