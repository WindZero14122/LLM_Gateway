using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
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
        AddCodexWindow(windows, "5 小时限额", snapshot.Primary, "primary");
        AddCodexWindow(windows, "周限额", snapshot.Secondary, "secondary");
        var credits = snapshot.Credits is { } value
            ? ProviderQuotaText.Credits(value.Unlimited, value.HasCredits, value.Balance)
            : null;
        return new(title, snapshot.FetchedAtUtc,
            ProviderQuotaText.AccountInfo(snapshot.PlanType, null, credits),
            [new OAuthQuotaReferenceGroup(string.Empty, null, windows, Key: "codex")], status);
    }

    internal static OAuthQuotaReferencePresentation FromAntigravity(
        string title,
        AntigravityQuotaSnapshot snapshot,
        string? status = null)
    {
        var groups = snapshot.Groups.Select(group =>
        {
            var windows = group.Buckets
                .Select((bucket, index) => (Bucket: bucket, Index: index, Kind: GetAntigravityWindowKind(bucket)))
                .OrderBy(item => item.Kind)
                .ThenBy(item => item.Index)
                .Select(item =>
                {
                    var bucket = item.Bucket;
                    var remaining = bucket.Disabled ? null : bucket.GetRemainingPercent();
                    decimal? used = remaining is { } percent ? 100m - percent : null;
                    var state = remaining switch
                    {
                        > 50m => QuotaRingState.Green,
                        > 20m => QuotaRingState.Yellow,
                        { } => QuotaRingState.Red,
                        _ => QuotaRingState.Unknown
                    };
                    string? estimateStatus = bucket.EstimatedAmountCny is null ? bucket.EstimateStatus : null;
                    string? estimateReference = bucket.EstimateReference;
                    if (bucket.EstimateMetadata is { } meta && meta.Warnings.Count > 0)
                    {
                        var warningDetail = string.Join("; ", meta.Warnings);
                        estimateReference = string.IsNullOrWhiteSpace(estimateReference)
                            ? warningDetail
                            : $"{estimateReference} ({warningDetail})";
                    }

                    var windowKey = !string.IsNullOrWhiteSpace(bucket.BucketId) ? bucket.BucketId : bucket.DisplayName;
                    return new OAuthQuotaReferenceWindow(
                        GetAntigravityWindowDisplayName(bucket, item.Kind),
                        used,
                        remaining,
                        bucket.ResetsAtUtc,
                        bucket.ResetDescription,
                        bucket.GetRemainingSweepFraction(),
                        state,
                        bucket.EstimatedAmountCny,
                        estimateStatus,
                        estimateReference,
                        bucket.EstimateMetadata,
                        windowKey);
                }).ToArray();

            var groupKey = !string.IsNullOrWhiteSpace(group.Id) ? group.Id : group.DisplayName;
            return new OAuthQuotaReferenceGroup(
                GetAntigravityGroupDisplayName(group.DisplayName),
                LocalizeAntigravityGroupDescription(group.Description),
                windows,
                groupKey);
        }).ToArray();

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
        CodexOAuthUsageWindow? window,
        string key)
    {
        if (window is null) return;
        var remaining = window.RemainingPercent;
        var state = ProviderQuotaUsageCalculator.GetRemainingRingState(window.UsedPercent, 100m);
        windows.Add(new(label, window.UsedPercent, remaining, window.ResetsAtUtc, null,
            ProviderQuotaUsageCalculator.GetRemainingSweepFraction(window.UsedPercent, 100m), state, Key: key,
            ShowsPace: true, Pace: window.DisplayPace));
    }

    internal static string FormatCodexPace(
        OAuthQuotaPace? pace,
        DateTimeOffset? fetchedAtUtc,
        DateTimeOffset? resetsAtUtc,
        DateTimeOffset now,
        bool unavailable)
    {
        var status = GetCodexPaceExpiry(pace, fetchedAtUtc, resetsAtUtc, now, unavailable) is not null
            ? pace?.Status : null;
        return status switch
        {
            OAuthQuotaPaceStatus.OnTrack => "预计够用",
            OAuthQuotaPaceStatus.NearLimit => "接近临界",
            OAuthQuotaPaceStatus.LikelyExhaustedEarly => "可能提前用完",
            _ => "暂无法预测"
        };
    }

    internal static DateTimeOffset? GetCodexPaceExpiry(
        OAuthQuotaPace? pace,
        DateTimeOffset? fetchedAtUtc,
        DateTimeOffset? resetsAtUtc,
        DateTimeOffset now,
        bool unavailable)
    {
        var maxAge = TimeSpan.FromMinutes(15);
        if (unavailable || pace?.Status is not (OAuthQuotaPaceStatus.OnTrack or OAuthQuotaPaceStatus.NearLimit
            or OAuthQuotaPaceStatus.LikelyExhaustedEarly)
            || fetchedAtUtc is not { } fetched || fetched > now || now - fetched >= maxAge
            || resetsAtUtc is not { } reset || reset <= now)
            return null;

        return reset - fetched <= maxAge ? reset : fetched + maxAge;
    }

    private static AntigravityQuotaWindowKind GetAntigravityWindowKind(AntigravityQuotaBucket bucket)
        => (bucket with { Disabled = false }).GetWindowMinutes() switch
        {
            300 => AntigravityQuotaWindowKind.FiveHours,
            10_080 => AntigravityQuotaWindowKind.Weekly,
            _ => AntigravityQuotaWindowKind.Other
        };

    private static string GetAntigravityWindowDisplayName(
        AntigravityQuotaBucket bucket,
        AntigravityQuotaWindowKind kind)
        => kind switch
        {
            AntigravityQuotaWindowKind.FiveHours => "5 小时限额",
            AntigravityQuotaWindowKind.Weekly => "周限额",
            _ => bucket.DisplayName
        };

    private static string GetAntigravityGroupDisplayName(string displayName)
    {
        var normalized = displayName.Trim();
        if (normalized.Equals("Gemini", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("Gemini Models", StringComparison.OrdinalIgnoreCase))
            return "Gemini 模型";
        if (normalized.Equals("Claude and GPT models", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("Claude & GPT models", StringComparison.OrdinalIgnoreCase))
            return "Claude 与 GPT 模型";
        if (normalized.Equals("Quota", StringComparison.OrdinalIgnoreCase))
            return "额度";
        return displayName;
    }

    private static string? LocalizeAntigravityGroupDescription(string? description)
    {
        const string prefix = "Models within this group:";
        if (description?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
            return "组内模型：" + description[prefix.Length..].TrimStart();
        return description;
    }

    private enum AntigravityQuotaWindowKind
    {
        FiveHours,
        Weekly,
        Other
    }
}

internal sealed record OAuthQuotaReferenceGroup(
    string DisplayName,
    string? Description,
    IReadOnlyList<OAuthQuotaReferenceWindow> Windows,
    string? Key = null);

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
    string? EstimateReference = null,
    LLMGateway.Core.OAuth.OAuthQuotaEstimateMetadata? EstimateMetadata = null,
    string? Key = null,
    bool ShowsPace = false,
    OAuthQuotaPace? Pace = null);


