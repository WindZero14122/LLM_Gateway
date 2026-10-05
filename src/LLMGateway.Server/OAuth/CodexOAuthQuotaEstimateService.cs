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
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(pricingByProviderModelId);

        var snapshots = await _historyStore
            .GetAsync(providerId, accountId, fromUtc, toUtc, cancellationToken)
            .ConfigureAwait(false);

        var primary = await EvaluateLatestWindowAsync(
                providerId,
                snapshots,
                static snapshot => snapshot.Primary,
                pricingByProviderModelId,
                cancellationToken)
            .ConfigureAwait(false);
        var secondary = await EvaluateLatestWindowAsync(
                providerId,
                snapshots,
                static snapshot => snapshot.Secondary,
                pricingByProviderModelId,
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
                    isHistorical: index > 0,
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
                isHistorical: false);
        }

        if (observedDelta is not { } delta || delta < CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
        {
            return Unavailable(
                segment,
                "awaiting_usage_change",
                observedDelta,
                unknownAttemptCount: 0,
                isHistorical);
        }

        // 读取具有分项容错的计价证据
        var evidence = await _usageReader.ReadQuotaPricingEvidenceAsync(
                providerId,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                pricingByProviderModelId,
                oauthAccountScopeKey: null,
                recognizedProviderModelIds: null,
                cancellationToken)
            .ConfigureAwait(false);

        // 如果全部调用均无价格，或可计费金额等于 0，则无法计算有效周期金额
        if (evidence.KnownCostCny <= 0m)
        {
            var reasonCode = (evidence.UnpricedAttemptCount > 0 || evidence.PartiallyPricedAttemptCount > 0)
                ? "unpriced_gateway_usage"
                : "no_gateway_cost";

            return Unavailable(
                segment,
                reasonCode,
                observedDelta,
                evidence.UnpricedAttemptCount,
                isHistorical);
        }

        var warnings = new List<string>(evidence.Warnings);
        // OpenAI 目前在逻辑请求层面尚未绑定单独的 OAuth AccountId 账本，增加审计警告
        warnings.Add("account_usage_scope_unverified");
        if (delta < CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
        {
            warnings.Add("small_observed_delta");
        }

        var quality = (evidence.Quality == QuotaEstimateQuality.Complete &&
                       delta >= CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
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
            evidence.UnpricedAttemptCount + evidence.PartiallyPricedAttemptCount,
            segment.Count,
            minimumObservedPercentDelta: CodexOAuthQuotaEstimator.LowThresholdObservedPercentDelta,
            metadata: metadata);

        if (estimate is null)
        {
            return Unavailable(
                segment,
                evidence.KnownCostCny > 0m ? "awaiting_usage_change" : "no_gateway_cost",
                observedDelta,
                evidence.UnpricedAttemptCount,
                isHistorical,
                metadata);
        }

        return new WindowEvaluation(
            estimate,
            new CodexOAuthQuotaWindowDiagnostic(
                "available",
                "available",
                segment.Count,
                decimal.Round(observedDelta!.Value, 2, MidpointRounding.AwayFromZero),
                evidence.UnpricedAttemptCount,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                isHistorical,
                metadata));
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
        OAuthQuotaEstimateMetadata? metadata = null)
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
                metadata));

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

        var startedAfterReset = false;
        foreach (var raw in rawSegments)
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

