using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.Quota;

namespace LLMGateway.App;

internal sealed record OAuthQuotaReferencePresentation(
    string Title,
    DateTimeOffset? FetchedAtUtc,
    string? AccountInfo,
    IReadOnlyList<OAuthQuotaReferenceGroup> Groups,
    string? Status = null)
{
    internal static OAuthQuotaReferencePresentation FromCodex(
        string title,
        CodexOAuthUsageSnapshot snapshot,
        string? status = null)
    {
        var windows = new List<OAuthQuotaReferenceWindow>();
        AddCodexWindow(windows, "5 小时限额", snapshot.Primary);
        AddCodexWindow(windows, "周限额", snapshot.Secondary);
        var credits = snapshot.Credits is { } value
            ? ProviderQuotaText.Credits(value.Unlimited, value.HasCredits, value.Balance)
            : null;
        return new(title, snapshot.FetchedAtUtc,
            ProviderQuotaText.AccountInfo(snapshot.PlanType, null, credits),
            [new OAuthQuotaReferenceGroup(string.Empty, null, windows)], status);
    }

    internal static OAuthQuotaReferencePresentation FromAntigravity(
        string title,
        AntigravityQuotaSnapshot snapshot,
        string? status = null)
    {
        var groups = snapshot.Groups.Select(group => new OAuthQuotaReferenceGroup(
            group.DisplayName,
            group.Description,
            group.Buckets.Select(bucket =>
            {
                var remaining = bucket.Disabled ? null : bucket.GetRemainingPercent();
                decimal? used = remaining is { } percent ? 100m - percent : null;
                var state = remaining switch
                {
                    > 50m => QuotaRingState.Green,
                    > 20m => QuotaRingState.Yellow,
                    { } => QuotaRingState.Red,
                    _ => QuotaRingState.Unknown
                };
                return new OAuthQuotaReferenceWindow(
                    bucket.DisplayName,
                    used,
                    remaining,
                    bucket.ResetsAtUtc,
                    bucket.ResetDescription,
                    remaining is { } known ? (double?)(known / 100m) : null,
                    state,
                    bucket.EstimatedAmountCny,
                    bucket.EstimatedAmountCny is null ? bucket.EstimateStatus : null,
                    bucket.EstimateReference);
            }).ToArray())).ToArray();

        var accountName = string.IsNullOrWhiteSpace(snapshot.AccountDisplayName)
            ? null
            : "账号 " + snapshot.AccountDisplayName.Trim();
        var accountInfo = ProviderQuotaText.AccountInfo(snapshot.PlanType, null, accountName,
            snapshot.IdentityStatus == AntigravityQuotaIdentityStatus.Unverified
                ? "账号身份未核实"
                : string.Empty);
        return new(title, snapshot.FetchedAtUtc, accountInfo, groups, status);
    }

    internal static OAuthQuotaReferencePresentation Empty(string title, string status)
        => new(title, null, null, Array.Empty<OAuthQuotaReferenceGroup>(), status);

    private static void AddCodexWindow(
        ICollection<OAuthQuotaReferenceWindow> windows,
        string label,
        CodexOAuthUsageWindow? window)
    {
        if (window is null) return;
        var remaining = window.RemainingPercent;
        var state = ProviderQuotaUsageCalculator.GetRemainingRingState(window.UsedPercent, 100m);
        windows.Add(new(label, window.UsedPercent, remaining, window.ResetsAtUtc, null,
            ProviderQuotaUsageCalculator.GetRemainingSweepFraction(window.UsedPercent, 100m), state));
    }
}

internal sealed record OAuthQuotaReferenceGroup(
    string DisplayName,
    string? Description,
    IReadOnlyList<OAuthQuotaReferenceWindow> Windows);

internal sealed record OAuthQuotaReferenceWindow(
    string DisplayName,
    decimal? UsedPercent,
    decimal? RemainingPercent,
    DateTimeOffset? ResetsAtUtc,
    string? ResetDescription,
    double? RemainingSweepFraction,
    QuotaRingState RingState,
    decimal? EstimateValue = null,
    string? EstimateStatus = null,
    string? EstimateReference = null);
