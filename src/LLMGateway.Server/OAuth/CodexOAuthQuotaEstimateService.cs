using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Quota;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Combines persisted Codex quota observations with current model prices and
/// the gateway usage ledger. The result is an estimate for the desktop display
/// only; it never changes provider routing or request behavior.
/// </summary>
public sealed class CodexOAuthQuotaEstimateService(
    ICodexOAuthQuotaHistoryStore historyStore,
    SqliteProviderQuotaUsageReader usageReader)
{
    private const int MaximumSegmentsToInspect = 12;
    private readonly ICodexOAuthQuotaHistoryStore _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));
    private readonly SqliteProviderQuotaUsageReader _usageReader = usageReader ?? throw new ArgumentNullException(nameof(usageReader));

    public async Task<CodexOAuthQuotaEstimateResult> EstimateAsync(
        string providerId,
        string accountId,
        string accountScopeKey,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountScopeKey);
        ArgumentNullException.ThrowIfNull(pricingByProviderModelId);

        var snapshots = await _historyStore
            .GetAsync(providerId, accountId, accountScopeKey, fromUtc, toUtc, cancellationToken)
            .ConfigureAwait(false);

        var primary = await EvaluateLatestWindowAsync(
                providerId,
                snapshots,
                static snapshot => snapshot.Primary,
                pricingByProviderModelId,
                accountScopeKey,
                toUtc,
                cancellationToken)
            .ConfigureAwait(false);
        var secondary = await EvaluateLatestWindowAsync(
                providerId,
                snapshots,
                static snapshot => snapshot.Secondary,
                pricingByProviderModelId,
                accountScopeKey,
                toUtc,
                cancellationToken)
            .ConfigureAwait(false);

        return new(
            snapshots.Count,
            fromUtc,
            toUtc,
            primary.Estimate,
            secondary.Estimate,
            primary.Diagnostic,
            secondary.Diagnostic);
    }

    private async Task<WindowEvaluation> EvaluateLatestWindowAsync(
        string providerId,
        IReadOnlyList<CodexOAuthUsageSnapshot> snapshots,
        Func<CodexOAuthUsageSnapshot, CodexOAuthUsageWindow?> windowSelector,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        string accountScopeKey,
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken)
    {
        var segments = FindWindowSegments(snapshots, windowSelector)
            .OrderByDescending(static segment => segment.To.FetchedAtUtc)
            .Take(MaximumSegmentsToInspect)
            .ToArray();
        if (segments.Length == 0)
        {
            return NotObserved(snapshots.Count == 0 ? "no_observations" : "quota_window_not_reported");
        }

        WindowEvaluation? latestEvaluation = null;
        for (var index = 0; index < segments.Length; index++)
        {
            var evaluation = await EvaluateSegmentAsync(
                    providerId,
                    segments[index],
                    pricingByProviderModelId,
                    accountScopeKey,
                    isHistorical: index > 0 || IsHistorical(segments[index], asOfUtc),
                    cancellationToken)
                .ConfigureAwait(false);
            latestEvaluation ??= evaluation;
            if (evaluation.Estimate is not null)
            {
                return evaluation;
            }
        }

        return latestEvaluation ??
               NotObserved(snapshots.Count == 0 ? "no_observations" : "quota_window_not_reported");
    }

    private async Task<WindowEvaluation> EvaluateSegmentAsync(
        string providerId,
        WindowSegment segment,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        string accountScopeKey,
        bool isHistorical,
        CancellationToken cancellationToken)
    {
        var from = segment.From;
        var to = segment.To;
        var observedDelta = segment.Count >= 2
            ? to.Window.UsedPercent!.Value - from.Window.UsedPercent!.Value
            : (decimal?)null;

        if (segment.Count < 2)
        {
            return Unavailable(
                segment,
                segment.StartedAfterReset ? "quota_window_reset_waiting" : "insufficient_observations",
                observedDelta,
                unknownAttemptCount: 0,
                isHistorical,
                warnings: isHistorical ? ["historical_observation"] : null);
        }

        if (observedDelta is not { } delta || delta < CodexOAuthQuotaEstimator.LowThresholdObservedPercentDelta)
        {
            return Unavailable(
                segment,
                "awaiting_usage_change",
                observedDelta,
                unknownAttemptCount: 0,
                isHistorical,
                warnings: isHistorical
                    ? ["historical_observation", "small_observed_delta"]
                    : ["small_observed_delta"]);
        }

        // 读取具有分项容错的计价证据
        var evidence = await _usageReader.ReadQuotaPricingEvidenceAsync(
                providerId,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                pricingByProviderModelId,
                oauthAccountScopeKey: accountScopeKey,
                recognizedProviderModelIds: null,
                cancellationToken: cancellationToken,
                treatMissingOutputAsPartial: true)
            .ConfigureAwait(false);

        // 如果完全没有可计费成本证据，则无法计算有效周期金额。
        if (evidence.KnownCostCny is not > 0m)
        {
            var reasonCode = evidence.UnpricedAttemptCount > 0 || evidence.PartiallyPricedAttemptCount > 0
                ? "unpriced_gateway_usage"
                : evidence.UnattributedAttemptCount > 0
                    ? "unattributed_gateway_usage"
                    : "no_gateway_cost";
            var unavailableWarnings = new List<string>(evidence.Warnings);
            if (delta < CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
            {
                unavailableWarnings.Add("small_observed_delta");
            }
            if (isHistorical)
            {
                unavailableWarnings.Add("historical_observation");
            }
            var unavailableMetadata = new OAuthQuotaEstimateMetadata(
                QuotaEstimateQuality.Conservative,
                isHistorical,
                decimal.Round(delta, 2, MidpointRounding.AwayFromZero),
                evidence.KnownCostCny,
                evidence.FullyPricedAttemptCount,
                evidence.PartiallyPricedAttemptCount,
                evidence.UnpricedAttemptCount,
                evidence.UnattributedAttemptCount,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                unavailableWarnings);

            return Unavailable(
                segment,
                reasonCode,
                observedDelta,
                evidence.UnpricedAttemptCount + evidence.PartiallyPricedAttemptCount + evidence.UnattributedAttemptCount,
                isHistorical,
                unavailableMetadata,
                unavailableWarnings);
        }

        var warnings = new List<string>(evidence.Warnings);
        if (delta < CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
        {
            warnings.Add("small_observed_delta");
        }
        if (isHistorical)
        {
            warnings.Add("historical_observation");
        }

        var quality = evidence.Quality == QuotaEstimateQuality.Complete &&
                       !isHistorical &&
                       delta >= CodexOAuthQuotaEstimator.MinimumObservedPercentDelta &&
                       warnings.Count == 0
            ? QuotaEstimateQuality.Complete
            : QuotaEstimateQuality.Conservative;

        var metadata = new OAuthQuotaEstimateMetadata(
            quality,
            isHistorical,
            decimal.Round(delta, 2, MidpointRounding.AwayFromZero),
            evidence.KnownCostCny,
            evidence.FullyPricedAttemptCount,
            evidence.PartiallyPricedAttemptCount,
            evidence.UnpricedAttemptCount,
            evidence.UnattributedAttemptCount,
            from.FetchedAtUtc,
            to.FetchedAtUtc,
            warnings);

        var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
            from.Window,
            from.FetchedAtUtc,
            to.Window,
            to.FetchedAtUtc,
            evidence.KnownCostCny,
            evidence.UnpricedAttemptCount + evidence.PartiallyPricedAttemptCount + evidence.UnattributedAttemptCount,
            segment.Count,
            minimumObservedPercentDelta: CodexOAuthQuotaEstimator.LowThresholdObservedPercentDelta,
            metadata: metadata);

        if (estimate is null)
        {
            return Unavailable(
                segment,
                evidence.KnownCostCny is > 0m ? "awaiting_usage_change" : "no_gateway_cost",
                observedDelta,
                evidence.UnpricedAttemptCount + evidence.PartiallyPricedAttemptCount + evidence.UnattributedAttemptCount,
                isHistorical,
                metadata,
                warnings);
        }

        metadata = metadata with { Confidence = estimate.Confidence };
        estimate = estimate with { Metadata = metadata };

        return new WindowEvaluation(
            estimate,
            new CodexOAuthQuotaWindowDiagnostic(
                "available",
                "available",
                segment.Count,
                decimal.Round(observedDelta!.Value, 2, MidpointRounding.AwayFromZero),
                evidence.UnpricedAttemptCount + evidence.PartiallyPricedAttemptCount + evidence.UnattributedAttemptCount,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                isHistorical,
                metadata,
                warnings));
    }

    private static WindowEvaluation NotObserved(string reasonCode)
        => new(
            null,
            new CodexOAuthQuotaWindowDiagnostic(
                "unavailable",
                reasonCode,
                0,
                null,
                0,
                null,
                null));

    private static WindowEvaluation Unavailable(
        WindowSegment segment,
        string reasonCode,
        decimal? observedDelta,
        int unknownAttemptCount,
        bool isHistorical,
        OAuthQuotaEstimateMetadata? metadata = null,
        IReadOnlyList<string>? warnings = null)
        => new(
            null,
            new CodexOAuthQuotaWindowDiagnostic(
                "unavailable",
                reasonCode,
                segment.Count,
                observedDelta,
                Math.Max(0, unknownAttemptCount),
                segment.From.FetchedAtUtc,
                segment.To.FetchedAtUtc,
                isHistorical,
                metadata,
                warnings));

    private static bool IsHistorical(WindowSegment segment, DateTimeOffset asOfUtc)
        => asOfUtc - segment.To.FetchedAtUtc > TimeSpan.FromMinutes(5) ||
           (segment.To.Window.ResetsAtUtc is { } resetAtUtc && resetAtUtc <= asOfUtc);

    private static IReadOnlyList<WindowSegment> FindWindowSegments(
        IReadOnlyList<CodexOAuthUsageSnapshot> snapshots,
        Func<CodexOAuthUsageSnapshot, CodexOAuthUsageWindow?> windowSelector)
    {
        var segments = new List<WindowSegment>();
        var validSnapshots = snapshots
            .Select(s => (Snapshot: s, Window: windowSelector(s)))
            .Where(item => item.Window?.UsedPercent is not null)
            .OrderBy(item => item.Snapshot.FetchedAtUtc)
            .ToArray();

        if (validSnapshots.Length == 0) return segments;

        var rawSegments = OAuthQuotaReferenceCalculator.SplitIntoSegments(
            validSnapshots,
            item => (item.Window!.UsedPercent!.Value, item.Window.WindowMinutes, item.Window.ResetsAtUtc, item.Snapshot.FetchedAtUtc));
        var resetAwareSegments = new List<IReadOnlyList<(CodexOAuthUsageSnapshot Snapshot, CodexOAuthUsageWindow? Window)>>();
        foreach (var rawSegment in rawSegments)
        {
            var current = new List<(CodexOAuthUsageSnapshot Snapshot, CodexOAuthUsageWindow? Window)>();
            foreach (var item in rawSegment)
            {
                if (current.Count > 0 &&
                    current[^1].Window!.ResetsAtUtc is { } resetAtUtc &&
                    current[^1].Snapshot.FetchedAtUtc < resetAtUtc &&
                    item.Snapshot.FetchedAtUtc >= resetAtUtc)
                {
                    resetAwareSegments.Add(current.ToArray());
                    current.Clear();
                }

                current.Add(item);
            }

            if (current.Count > 0)
            {
                resetAwareSegments.Add(current.ToArray());
            }
        }

        var startedAfterReset = false;
        foreach (var raw in resetAwareSegments)
        {
            var observations = raw.Select(r => new WindowObservation(r.Snapshot.FetchedAtUtc, r.Window!)).ToArray();
            segments.Add(new WindowSegment(observations, startedAfterReset));
            startedAfterReset = true; // 切割后下一段代表新周期
        }

        return segments;
    }

    private sealed record WindowObservation(
        DateTimeOffset FetchedAtUtc,
        CodexOAuthUsageWindow Window);

    private sealed record WindowSegment(
        IReadOnlyList<WindowObservation> Observations,
        bool StartedAfterReset)
    {
        public int Count => Observations.Count;

        public WindowObservation From => Observations[0];

        public WindowObservation To => Observations[^1];
    }

    private sealed record WindowEvaluation(
        CodexOAuthQuotaWindowEstimate? Estimate,
        CodexOAuthQuotaWindowDiagnostic Diagnostic);
}

