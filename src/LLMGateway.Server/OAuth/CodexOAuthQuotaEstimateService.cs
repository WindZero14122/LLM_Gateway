using LLMGateway.Core;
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

        // The primary and secondary windows reset independently. Evaluate each
        // one from its own comparable segment so a short-window reset cannot
        // hide a valid weekly observation.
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

        var cost = await _usageReader.GetCompleteCostWithPricingAsync(
                providerId,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                pricingByProviderModelId,
                cancellationToken)
            .ConfigureAwait(false);
        if (cost.UnknownAttemptCount > 0)
        {
            return Unavailable(
                segment,
                "unpriced_gateway_usage",
                observedDelta,
                cost.UnknownAttemptCount,
                isHistorical);
        }

        var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
            from.Window,
            from.FetchedAtUtc,
            to.Window,
            to.FetchedAtUtc,
            cost.KnownCostCny,
            cost.UnknownAttemptCount,
            segment.Count);
        if (estimate is null)
        {
            return Unavailable(
                segment,
                cost.KnownCostCny is > 0m ? "awaiting_usage_change" : "no_gateway_cost",
                observedDelta,
                cost.UnknownAttemptCount,
                isHistorical);
        }

        return new WindowEvaluation(
            estimate,
            new CodexOAuthQuotaWindowDiagnostic(
                "available",
                "available",
                segment.Count,
                decimal.Round(observedDelta!.Value, 2, MidpointRounding.AwayFromZero),
                cost.UnknownAttemptCount,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                isHistorical));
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
        bool isHistorical)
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
                isHistorical));

    private static IReadOnlyList<WindowSegment> FindWindowSegments(
        IReadOnlyList<CodexOAuthUsageSnapshot> snapshots,
        Func<CodexOAuthUsageSnapshot, CodexOAuthUsageWindow?> windowSelector)
    {
        var segments = new List<WindowSegment>();
        var current = new List<WindowObservation>();
        var startedAfterReset = false;

        foreach (var snapshot in snapshots.OrderBy(static item => item.FetchedAtUtc))
        {
            var window = windowSelector(snapshot);
            if (window?.UsedPercent is null)
            {
                Flush();
                startedAfterReset = false;
                continue;
            }

            if (current.Count > 0 &&
                (!SameMeasurementEpoch(current[^1].Window, window) ||
                 window.UsedPercent < current[^1].Window.UsedPercent))
            {
                Flush();
                startedAfterReset = true;
            }

            current.Add(new WindowObservation(snapshot.FetchedAtUtc, window));
        }

        Flush();
        return segments;

        void Flush()
        {
            if (current.Count == 0)
            {
                return;
            }

            segments.Add(new WindowSegment(current.ToArray(), startedAfterReset));
            current.Clear();
        }
    }

    private static bool SameMeasurementEpoch(CodexOAuthUsageWindow left, CodexOAuthUsageWindow right)
    {
        if (left.WindowMinutes is { } leftMinutes &&
            right.WindowMinutes is { } rightMinutes &&
            leftMinutes != rightMinutes)
        {
            return false;
        }

        if (left.ResetsAtUtc is { } leftReset &&
            right.ResetsAtUtc is { } rightReset)
        {
            return Math.Abs((leftReset - rightReset).TotalSeconds) < 1;
        }

        return left.ResetsAtUtc is null && right.ResetsAtUtc is null;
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
