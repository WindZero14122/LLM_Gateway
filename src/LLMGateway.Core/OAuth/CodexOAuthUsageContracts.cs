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

/// <summary>One interval observation fed into multi-interval robust quota estimation.</summary>
public sealed record QuotaIntervalObservation(
    DateTimeOffset ObservedFromUtc,
    DateTimeOffset ObservedToUtc,
    decimal ObservedPercentDelta,
    decimal KnownCostCny,
    int FullyPricedAttemptCount,
    int PartiallyPricedAttemptCount,
    int UnpricedAttemptCount,
    int UnattributedAttemptCount,
    int BoundaryExcludedAttemptCount,
    int MissingFinishedAtAttemptCount,
    int SampleCount,
    bool IsHistorical,
    int? WindowMinutes,
    DateTimeOffset? ResetsAtUtc,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Pure formula for inferring a cycle limit from an account percentage delta
/// and the gateway's known CNY cost over the same interval.
/// </summary>
public static class CodexOAuthQuotaEstimator
{
    public const decimal MinimumObservedPercentDelta = 0.5m;
    public const decimal LowThresholdObservedPercentDelta = 0.1m;
    public const decimal RobustIntervalPercentDelta = 5m;

    public static CodexOAuthQuotaWindowEstimate? CombineIntervalEstimates(
        IReadOnlyList<QuotaIntervalObservation> observations,
        decimal? currentCycleFloorCny = null)
    {
        ArgumentNullException.ThrowIfNull(observations);
        var candidates = new List<(QuotaIntervalObservation Obs, decimal ImpliedLimit, decimal Weight)>();
        foreach (var obs in observations)
        {
            if (obs.ObservedToUtc <= obs.ObservedFromUtc ||
                obs.ObservedPercentDelta < LowThresholdObservedPercentDelta ||
                obs.KnownCostCny <= 0m)
            {
                continue;
            }

            var implied = obs.KnownCostCny * 100m / obs.ObservedPercentDelta;
            var totalAttempts = obs.FullyPricedAttemptCount + obs.PartiallyPricedAttemptCount +
                                obs.UnpricedAttemptCount + obs.UnattributedAttemptCount +
                                obs.BoundaryExcludedAttemptCount + obs.MissingFinishedAtAttemptCount;
            var coverage = totalAttempts > 0
                ? (obs.FullyPricedAttemptCount + 0.5m * obs.PartiallyPricedAttemptCount) / totalAttempts
                : 0m;
            var recency = obs.IsHistorical ? 0.65m : 1.0m;
            var weight = obs.ObservedPercentDelta * Math.Max(0.1m, coverage) * recency;
            if (weight > 0m)
            {
                candidates.Add((obs, implied, weight));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        // External non-gateway usage dilutes (lowers) knownCost/delta. When multiple
        // intervals exist, reject severe downward outliers relative to the weighted 75th percentile.
        var filtered = candidates;
        var outlierDropped = false;
        if (candidates.Count >= 2)
        {
            var q75 = WeightedQuantile(candidates, 0.75m);
            var threshold = q75 * 0.5m;
            var kept = candidates.Where(c => c.ImpliedLimit >= threshold).ToList();
            if (kept.Count > 0 && kept.Count < candidates.Count)
            {
                filtered = kept;
                outlierDropped = true;
            }
        }

        var estimated = decimal.Round(WeightedQuantile(filtered, 0.5m), 2, MidpointRounding.AwayFromZero);
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in filtered)
        {
            foreach (var warning in item.Obs.Warnings)
            {
                if (!string.IsNullOrWhiteSpace(warning))
                {
                    warnings.Add(warning);
                }
            }
        }

        if (outlierDropped)
        {
            warnings.Add("outlier_intervals_filtered");
        }

        if (currentCycleFloorCny is { } floor && floor > 0m && estimated < floor)
        {
            estimated = decimal.Round(floor, 2, MidpointRounding.AwayFromZero);
            warnings.Add("floor_adjusted_by_current_cycle_spend");
        }

        var anchor = filtered.OrderByDescending(c => c.Obs.ObservedToUtc).First().Obs;
        var earliestFrom = filtered.Min(c => c.Obs.ObservedFromUtc);
        var latestTo = filtered.Max(c => c.Obs.ObservedToUtc);
        var totalDelta = filtered.Sum(c => c.Obs.ObservedPercentDelta);
        var totalCost = filtered.Sum(c => c.Obs.KnownCostCny);
        var fullyPriced = filtered.Sum(c => c.Obs.FullyPricedAttemptCount);
        var partiallyPriced = filtered.Sum(c => c.Obs.PartiallyPricedAttemptCount);
        var unpriced = filtered.Sum(c => c.Obs.UnpricedAttemptCount);
        var unattributed = filtered.Sum(c => c.Obs.UnattributedAttemptCount);
        var totalSamples = filtered.Sum(c => Math.Max(2, c.Obs.SampleCount));
        var unknownAttempts = unpriced + partiallyPriced + unattributed;
        var allHistorical = filtered.All(c => c.Obs.IsHistorical);
        var hasCleanCurrentInterval = filtered.Any(c =>
            !c.Obs.IsHistorical &&
            c.Obs.ObservedPercentDelta >= MinimumObservedPercentDelta &&
            c.Obs.PartiallyPricedAttemptCount == 0 &&
            c.Obs.UnpricedAttemptCount == 0 &&
            c.Obs.UnattributedAttemptCount == 0 &&
            c.Obs.Warnings.Count == 0);
        var quality = hasCleanCurrentInterval && unknownAttempts == 0 && !warnings.Contains("floor_adjusted_by_current_cycle_spend")
            ? QuotaEstimateQuality.Complete
            : QuotaEstimateQuality.Conservative;

        var confidence = quality == QuotaEstimateQuality.Complete && totalDelta >= 10m
            ? "高"
            : totalDelta >= RobustIntervalPercentDelta && unpriced == 0 && unattributed == 0
                ? "中"
                : "低";

        var metadata = new OAuthQuotaEstimateMetadata(
            quality,
            allHistorical,
            decimal.Round(totalDelta, 2, MidpointRounding.AwayFromZero),
            decimal.Round(totalCost, 6, MidpointRounding.AwayFromZero),
            fullyPriced,
            partiallyPriced,
            unpriced,
            unattributed,
            earliestFrom,
            latestTo,
            warnings.ToArray())
        {
            Confidence = confidence
        };

        return new CodexOAuthQuotaWindowEstimate(
            estimated,
            decimal.Round(totalDelta, 2, MidpointRounding.AwayFromZero),
            decimal.Round(totalCost, 6, MidpointRounding.AwayFromZero),
            unknownAttempts,
            totalSamples,
            earliestFrom,
            latestTo,
            anchor.WindowMinutes,
            anchor.ResetsAtUtc,
            confidence,
            metadata);
    }

    private static decimal WeightedQuantile(
        IReadOnlyList<(QuotaIntervalObservation Obs, decimal ImpliedLimit, decimal Weight)> items,
        decimal quantile)
    {
        var ordered = items.OrderBy(i => i.ImpliedLimit).ToArray();
        var totalWeight = ordered.Sum(i => i.Weight);
        var target = totalWeight * quantile;
        decimal cumulative = 0m;
        foreach (var item in ordered)
        {
            cumulative += item.Weight;
            if (cumulative >= target)
            {
                return item.ImpliedLimit;
            }
        }

        return ordered[^1].ImpliedLimit;
    }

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
