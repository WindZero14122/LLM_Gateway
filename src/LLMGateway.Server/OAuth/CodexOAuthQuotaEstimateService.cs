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
        var candidate = FindComparableSegments(snapshots)
            .OrderByDescending(static segment => segment.To.FetchedAtUtc)
            .FirstOrDefault();
        if (candidate is null || candidate.Count < 2)
        {
            return new(snapshots.Count, fromUtc, toUtc, null, null);
        }

        var cost = await _usageReader.GetCostWithPricingAsync(
                providerId,
                candidate.From.FetchedAtUtc,
                candidate.To.FetchedAtUtc,
                pricingByProviderModelId,
                cancellationToken)
            .ConfigureAwait(false);
        var pair = CodexOAuthQuotaEstimator.EstimateComparablePair(
            candidate.From.Primary,
            candidate.To.Primary,
            candidate.From.Secondary,
            candidate.To.Secondary,
            candidate.From.FetchedAtUtc,
            candidate.To.FetchedAtUtc,
            cost.KnownCostCny,
            cost.UnknownAttemptCount,
            candidate.Count);

        return pair is null
            ? new(snapshots.Count, fromUtc, toUtc, null, null)
            : new(snapshots.Count, fromUtc, toUtc, pair.Primary, pair.Secondary);
    }

    private static IEnumerable<ComparableWindowSegment> FindComparableSegments(
        IReadOnlyList<CodexOAuthUsageSnapshot> snapshots)
    {
        var current = new List<ComparableWindowObservation>();
        foreach (var snapshot in snapshots.OrderBy(static item => item.FetchedAtUtc))
        {
            if (snapshot.Primary?.UsedPercent is null || snapshot.Secondary?.UsedPercent is null)
            {
                if (current.Count > 0)
                {
                    yield return new(current.ToArray());
                    current.Clear();
                }

                continue;
            }

            var observation = new ComparableWindowObservation(
                snapshot.FetchedAtUtc,
                snapshot.Primary,
                snapshot.Secondary);
            if (current.Count > 0)
            {
                var previous = current[^1];
                if (!SameMeasurementEpoch(previous.Primary, observation.Primary) ||
                    !SameMeasurementEpoch(previous.Secondary, observation.Secondary) ||
                    observation.Primary.UsedPercent < previous.Primary.UsedPercent ||
                    observation.Secondary.UsedPercent < previous.Secondary.UsedPercent)
                {
                    yield return new(current.ToArray());
                    current.Clear();
                }
            }

            current.Add(observation);
        }

        if (current.Count > 0)
        {
            yield return new(current.ToArray());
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

    private sealed record ComparableWindowObservation(
        DateTimeOffset FetchedAtUtc,
        CodexOAuthUsageWindow Primary,
        CodexOAuthUsageWindow Secondary);

    private sealed record ComparableWindowSegment(IReadOnlyList<ComparableWindowObservation> Observations)
    {
        public int Count => Observations.Count;

        public ComparableWindowObservation From => Observations[0];

        public ComparableWindowObservation To => Observations[^1];
    }
}
