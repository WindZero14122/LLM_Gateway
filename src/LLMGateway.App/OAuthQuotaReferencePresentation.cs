using System.Globalization;
using System.Text.Json;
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

    internal static OAuthQuotaPace? ParseCodexPace(JsonElement window)
    {
        if (window.ValueKind != JsonValueKind.Object) return null;
        if (!window.TryGetProperty("paceStatus", out var statusElement) || statusElement.ValueKind != JsonValueKind.String)
            return null;
        OAuthQuotaPaceStatus? status = statusElement.GetString() switch
        {
            nameof(OAuthQuotaPaceStatus.OnTrack) => OAuthQuotaPaceStatus.OnTrack,
            nameof(OAuthQuotaPaceStatus.NearLimit) => OAuthQuotaPaceStatus.NearLimit,
            nameof(OAuthQuotaPaceStatus.LikelyExhaustedEarly) => OAuthQuotaPaceStatus.LikelyExhaustedEarly,
            nameof(OAuthQuotaPaceStatus.InsufficientData) => OAuthQuotaPaceStatus.InsufficientData,
            _ => null
        };
        if (status is not { } resolved) return null;
        return new OAuthQuotaPace(
            resolved,
            ReadSeconds(window, "projectedEarlyBySeconds"),
            ReadDecimal(window, "expectedUsedPercent"),
            ReadDecimal(window, "paceDeltaPercent"),
            ReadSeconds(window, "estimatedTimeToExhaustionSeconds"));

        static TimeSpan? ReadSeconds(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out var seconds))
                return null;
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0d)
                return null;
            return seconds >= TimeSpan.FromDays(365).TotalSeconds ? TimeSpan.FromDays(365) : TimeSpan.FromSeconds(seconds);
        }

        static decimal? ReadDecimal(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var prop)) return null;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var dec)) return dec;
            return prop.ValueKind == JsonValueKind.String &&
                   decimal.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out dec)
                ? dec : null;
        }
    }

    internal static string FormatCodexPace(
        OAuthQuotaPace? pace,
        DateTimeOffset? fetchedAtUtc,
        DateTimeOffset? resetsAtUtc,
        DateTimeOffset now,
        bool unavailable)
    {
        var maxAge = TimeSpan.FromMinutes(15);
        var isFresh = !unavailable &&
            fetchedAtUtc is { } fetched && fetched <= now && now - fetched < maxAge &&
            resetsAtUtc is { } reset && reset > now;

        if (!isFresh || pace is not { } value)
        {
            return "暂无法预测";
        }

        if (value.Status == OAuthQuotaPaceStatus.InsufficientData)
        {
            return "新周期统计中";
        }

        if (GetCodexPaceExpiry(value, fetchedAtUtc, resetsAtUtc, now, unavailable) is null)
        {
            return "暂无法预测";
        }

        return value.Status switch
        {
            OAuthQuotaPaceStatus.LikelyExhaustedEarly => FormatExhaustedPace(value),
            OAuthQuotaPaceStatus.NearLimit => value.PaceDeltaPercent is { } nearDelta
                ? $"接近上限节奏（{(nearDelta >= 0m ? "+" : "")}{nearDelta.ToString("0.#", CultureInfo.InvariantCulture)}%）"
                : "接近临界",
            OAuthQuotaPaceStatus.OnTrack => value.PaceDeltaPercent is <= -1m and { } reserveDelta
                ? $"预计够用（富余 {Math.Abs(reserveDelta).ToString("0.#", CultureInfo.InvariantCulture)}%）"
                : "预计够用",
            _ => "暂无法预测"
        };
    }

    private static string FormatExhaustedPace(OAuthQuotaPace pace)
    {
        if (pace.EstimatedTimeToExhaustion is { } eta)
        {
            if (eta <= TimeSpan.Zero)
            {
                return "额度已用尽";
            }

            var duration = FormatPaceDuration(eta);
            return pace.PaceDeltaPercent is > 0m and { } delta
                ? $"预计 {duration}后用完（超前 +{delta.ToString("0.#", CultureInfo.InvariantCulture)}%）"
                : $"预计 {duration}后用完";
        }

        return "可能提前用完";
    }

    internal static string FormatPaceDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1)) return "不到1分钟";
        if (duration < TimeSpan.FromHours(1))
        {
            var minutes = Math.Max(1L, (long)Math.Ceiling(duration.TotalMinutes));
            return $"{minutes}分钟";
        }

        var totalMinutes = Math.Max(1L, (long)Math.Ceiling(duration.TotalMinutes));
        if (totalMinutes < 24L * 60L)
        {
            var hours = totalMinutes / 60L;
            var minutes = totalMinutes % 60L;
            return minutes == 0L ? $"{hours}小时" : $"{hours}小时{minutes}分";
        }

        var days = totalMinutes / (24L * 60L);
        var remHours = (totalMinutes % (24L * 60L)) / 60L;
        return remHours == 0L ? $"{days}天" : $"{days}天{remHours}小时";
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


