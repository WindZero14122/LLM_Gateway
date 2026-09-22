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
        var primary = await EstimateWindowAsync(
                providerId,
                snapshots,
                static snapshot => snapshot.Primary,
                pricingByProviderModelId,
                cancellationToken)
            .ConfigureAwait(false);
        var secondary = await EstimateWindowAsync(
                providerId,
                snapshots,
                static snapshot => snapshot.Secondary,
                pricingByProviderModelId,
                cancellationToken)
            .ConfigureAwait(false);

        return new(snapshots.Count, fromUtc, toUtc, primary, secondary);
    }

    private async Task<CodexOAuthQuotaWindowEstimate?> EstimateWindowAsync(
        string providerId,
        IReadOnlyList<CodexOAuthUsageSnapshot> snapshots,
        Func<CodexOAuthUsageSnapshot, CodexOAuthUsageWindow?> selector,
        IReadOnlyDictionary<string, ProviderModelPricing> pricingByProviderModelId,
        CancellationToken cancellationToken)
    {
        var candidates = FindSegments(snapshots, selector)
            .Where(static segment => segment.Count >= 2)
            .OrderByDescending(static segment => segment.PercentDelta)
            .ThenByDescending(static segment => segment.To.FetchedAtUtc - segment.From.FetchedAtUtc)
            .ToArray();

        foreach (var candidate in candidates)
        {
            var cost = await _usageReader.GetCostWithPricingAsync(
                    providerId,
                    candidate.From.FetchedAtUtc,
                    candidate.To.FetchedAtUtc,
                    pricingByProviderModelId,
                    cancellationToken)
                .ConfigureAwait(false);
            var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
                candidate.From.Window,
                candidate.From.FetchedAtUtc,
                candidate.To.Window,
                candidate.To.FetchedAtUtc,
                cost.KnownCostCny,
                cost.UnknownAttemptCount,
                candidate.Count);
            if (estimate is not null)
            {
                return estimate;
            }
        }

        return null;
    }

    private static IEnumerable<WindowSegment> FindSegments(
        IReadOnlyList<CodexOAuthUsageSnapshot> snapshots,
        Func<CodexOAuthUsageSnapshot, CodexOAuthUsageWindow?> selector)
    {
        var current = new List<WindowObservation>();
        foreach (var snapshot in snapshots.OrderBy(static item => item.FetchedAtUtc))
        {
            var window = selector(snapshot);
            if (window?.UsedPercent is null)
            {
                continue;
            }

            var observation = new WindowObservation(snapshot.FetchedAtUtc, window);
            if (current.Count > 0)
            {
                var previous = current[^1];
                if (!SameMeasurementEpoch(previous.Window, observation.Window) ||
                    observation.Window.UsedPercent < previous.Window.UsedPercent)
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

    private sealed record WindowObservation(
        DateTimeOffset FetchedAtUtc,
        CodexOAuthUsageWindow Window);

    private sealed record WindowSegment(IReadOnlyList<WindowObservation> Observations)
    {
        public int Count => Observations.Count;

        public WindowObservation From => Observations[0];

        public WindowObservation To => Observations[^1];

        public decimal PercentDelta => To.Window.UsedPercent!.Value - From.Window.UsedPercent!.Value;
    }
}
