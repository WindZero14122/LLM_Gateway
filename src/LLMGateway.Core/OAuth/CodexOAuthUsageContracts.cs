namespace LLMGateway.Core;

using LLMGateway.Core.OAuth;

/// <summary>
/// A read-only quota snapshot returned for a Codex OAuth account. The live
/// snapshot can protect Responses sends; persisted history is also used as a
/// bounded fallback. It must not change routing, authentication, or provider
/// enablement.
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
    [System.Text.Json.Serialization.JsonIgnore]
    public OAuthQuotaPace? DisplayPace { get; init; }

    public decimal? RemainingPercent => UsedPercent is { } used
        ? Math.Clamp(100m - used, 0m, 100m)
        : null;
}

/// <summary>Optional purchased-credit information returned with Codex limits.</summary>
public sealed record CodexOAuthCreditsSnapshot(
    bool HasCredits,
    bool Unlimited,
    string? Balance);

/// <summary>
/// The persisted quota observation is deliberately separate from the live
/// OAuth credential. It contains no access token and supports quota estimates
/// plus a recent fallback when a live Codex usage read has a transient failure.
/// </summary>
public interface ICodexOAuthQuotaHistoryStore
{
    Task RecordAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        CodexOAuthUsageSnapshot snapshot,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CodexOAuthUsageSnapshot>> GetAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default);

    Task<CodexOAuthUsageSnapshot?> GetLatestAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        CancellationToken cancellationToken = default);
}

/// <summary>One inferred cycle limit for a server-reported quota window.</summary>
public sealed record CodexOAuthQuotaWindowEstimate(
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
    OAuthQuotaEstimateMetadata? Metadata = null)
{
    /// <summary>
    /// Compatibility field. An API-equivalent cycle estimate is not a
    /// guaranteed lower bound, even when its evidence is conservative.
    /// </summary>
    public bool IsLowerBound => false;
}

/// <summary>
/// Display-only explanation for one quota window when an estimate is not
/// available. Reason codes are stable API values; the desktop maps them to
/// localized text.
/// </summary>
public sealed record CodexOAuthQuotaWindowDiagnostic(
    string Status,
    string ReasonCode,
    int SampleCount,
    decimal? ObservedPercentDelta,
    int UnknownAttemptCount,
    DateTimeOffset? ObservedFromUtc,
    DateTimeOffset? ObservedToUtc,
    bool IsHistorical = false,
    OAuthQuotaEstimateMetadata? Metadata = null,
    IReadOnlyList<string>? Warnings = null);

/// <summary>Display-only inference results for the two Codex account windows.</summary>
public sealed record CodexOAuthQuotaEstimateResult(
    int SnapshotCount,
    DateTimeOffset LookbackFromUtc,
    DateTimeOffset LookbackToUtc,
    CodexOAuthQuotaWindowEstimate? Primary,
    CodexOAuthQuotaWindowEstimate? Secondary,
    CodexOAuthQuotaWindowDiagnostic PrimaryDiagnostic,
    CodexOAuthQuotaWindowDiagnostic SecondaryDiagnostic);

/// <summary>Estimates for the two quota windows, derived from the same observations.</summary>
public sealed record CodexOAuthQuotaEstimatePair(
    CodexOAuthQuotaWindowEstimate Primary,
    CodexOAuthQuotaWindowEstimate Secondary);

/// <summary>
/// Pure formula for inferring a cycle limit from an account percentage delta
/// and the gateway's known CNY cost over the same interval.
/// </summary>
public static class CodexOAuthQuotaEstimator
{
    public const decimal MinimumObservedPercentDelta = 0.5m;
    public const decimal LowThresholdObservedPercentDelta = 0.1m;

    public static CodexOAuthQuotaWindowEstimate? EstimateWindow(
        CodexOAuthUsageWindow fromWindow,
        DateTimeOffset fromUtc,
        CodexOAuthUsageWindow toWindow,
        DateTimeOffset toUtc,
        decimal? gatewayCostCny,
        int unknownAttemptCount,
        int sampleCount,
        decimal minimumObservedPercentDelta = LowThresholdObservedPercentDelta,
        OAuthQuotaEstimateMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(fromWindow);
        ArgumentNullException.ThrowIfNull(toWindow);
        if (toUtc <= fromUtc ||
            fromWindow.UsedPercent is not { } fromUsed ||
            toWindow.UsedPercent is not { } toUsed ||
            !OAuthQuotaReferenceCalculator.SameMeasurementEpoch(
                fromWindow.WindowMinutes,
                fromWindow.ResetsAtUtc,
                toWindow.WindowMinutes,
                toWindow.ResetsAtUtc) ||
            (fromWindow.ResetsAtUtc is { } resetAtUtc && resetAtUtc > fromUtc && resetAtUtc <= toUtc) ||
            gatewayCostCny is not { } knownCost ||
            knownCost <= 0m)
        {
            return null;
        }

        // A decrease means the provider reset or changed the measurement
        // epoch. Never infer a limit across that boundary.
        var delta = toUsed - fromUsed;
        if (delta < minimumObservedPercentDelta)
        {
            return null;
        }

        var estimated = decimal.Round(knownCost * 100m / delta, 2, MidpointRounding.AwayFromZero);
        var confidence = delta >= 5m && unknownAttemptCount == 0 && (metadata?.Quality != QuotaEstimateQuality.Conservative)
            ? "高"
            : delta >= 2m && unknownAttemptCount == 0 && (metadata?.Quality != QuotaEstimateQuality.Conservative)
                ? "中"
                : "低";
        if (metadata is not null)
        {
            metadata = metadata with { Confidence = confidence };
        }
        return new(
            estimated,
            decimal.Round(delta, 2, MidpointRounding.AwayFromZero),
            decimal.Round(knownCost, 6, MidpointRounding.AwayFromZero),
            Math.Max(0, unknownAttemptCount),
            Math.Max(2, sampleCount),
            fromUtc,
            toUtc,
            toWindow.WindowMinutes ?? fromWindow.WindowMinutes,
            toWindow.ResetsAtUtc ?? fromWindow.ResetsAtUtc,
            confidence,
            metadata);
    }

    public static CodexOAuthQuotaEstimatePair? EstimateComparablePair(
        CodexOAuthUsageWindow primaryFromWindow,
        CodexOAuthUsageWindow primaryToWindow,
        CodexOAuthUsageWindow secondaryFromWindow,
        CodexOAuthUsageWindow secondaryToWindow,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        decimal? gatewayCostCny,
        int unknownAttemptCount,
        int sampleCount)
    {
        if (unknownAttemptCount > 0)
        {
            return null;
        }

        var primary = EstimateWindow(
            primaryFromWindow,
            fromUtc,
            primaryToWindow,
            toUtc,
            gatewayCostCny,
            unknownAttemptCount,
            sampleCount);
        var secondary = EstimateWindow(
            secondaryFromWindow,
            fromUtc,
            secondaryToWindow,
            toUtc,
            gatewayCostCny,
            unknownAttemptCount,
            sampleCount);

        if (primary is null || secondary is null ||
            secondary.EstimatedCycleLimitCny < primary.EstimatedCycleLimitCny)
        {
            return null;
        }

        return new(primary, secondary);
    }
}
