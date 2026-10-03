using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.OAuth;

public sealed class AntigravityOAuthQuotaEstimateService(
    IAntigravityOAuthQuotaHistoryStore historyStore,
    SqliteProviderQuotaUsageReader usageReader)
{
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(7);
    private const int MaximumSegmentsToInspect = 6;

    private readonly IAntigravityOAuthQuotaHistoryStore _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));
    private readonly SqliteProviderQuotaUsageReader _usageReader = usageReader ?? throw new ArgumentNullException(nameof(usageReader));

    public async Task<AntigravityQuotaSnapshot> EnrichAsync(
        string providerId,
        string accountId,
        string? accountScopeKey,
        AntigravityQuotaSnapshot current,
        IReadOnlyList<StoredProviderModel> providerModels,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(providerModels);
        var now = current.FetchedAtUtc;
        var snapshots = accountScopeKey is null
            ? Array.Empty<AntigravityQuotaSnapshot>()
            : (await _historyStore.GetAsync(providerId, accountId, accountScopeKey, now - Lookback, now, cancellationToken).ConfigureAwait(false)).ToArray();

        var modelFamilies = providerModels
            .Where(model => string.Equals(model.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            .Select(model => (Model: model, Family: AntigravityModelFamily.FromModelId(model.UpstreamModelId)))
            .Where(static pair => pair.Family is not null)
            .GroupBy(static pair => pair.Family!, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                group => BuildModelPricing(group.Select(static pair => pair.Model)),
                StringComparer.Ordinal);

        var recognizedModelIds = modelFamilies.Values
            .SelectMany(static family => family.ModelIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var unassignedCounts = new Dictionary<(DateTimeOffset From, DateTimeOffset To), int>();

        var groups = new List<AntigravityQuotaGroup>(current.Groups.Count);
        foreach (var group in current.Groups)
        {
            var buckets = new List<AntigravityQuotaBucket>(group.Buckets.Count);
            foreach (var bucket in group.Buckets)
            {
                var estimate = await EstimateBucketAsync(
                    providerId,
                    accountScopeKey,
                    group,
                    bucket,
                    snapshots,
                    modelFamilies,
                    recognizedModelIds,
                    unassignedCounts,
                    cancellationToken).ConfigureAwait(false);
                buckets.Add(bucket with
                {
                    EstimatedAmountCny = estimate.AmountCny,
                    EstimateStatus = estimate.Status,
                    EstimateReference = estimate.Reference
                });
            }
            groups.Add(group with { Buckets = buckets });
        }

        return current with { Groups = groups };
    }

    private async Task<AntigravityQuotaBucketEstimate> EstimateBucketAsync(
        string providerId,
        string? accountScopeKey,
        AntigravityQuotaGroup group,
        AntigravityQuotaBucket currentBucket,
        IReadOnlyList<AntigravityQuotaSnapshot> snapshots,
        IReadOnlyDictionary<string, FamilyPricing> modelFamilies,
        IReadOnlyCollection<string> recognizedModelIds,
        IDictionary<(DateTimeOffset From, DateTimeOffset To), int> unassignedCounts,
        CancellationToken cancellationToken)
    {
        if (currentBucket.Disabled) return Unavailable(currentBucket, "此额度窗口当前不可用");
        if (currentBucket.GetRemainingPercent() is null) return Unavailable(currentBucket, "额度比例未知");
        if (accountScopeKey is null) return Unavailable(currentBucket, "Google 账号身份未核实，无法推算");
        if (group.ModelFamily is not { } family) return Unavailable(currentBucket, "额度分组无法映射到模型族");
        if (!modelFamilies.TryGetValue(family, out var pricing) || pricing.ModelIds.Length == 0)
            return Unavailable(currentBucket, "没有可归入此额度分组的网关模型");
        var windowMinutes = currentBucket.GetWindowMinutes();
        if (windowMinutes is null) return Unavailable(currentBucket, "额度周期无法识别");

        var segments = BuildSegments(snapshots, group.Id, currentBucket.BucketId, windowMinutes.Value)
            .OrderByDescending(static segment => segment.To.FetchedAtUtc)
            .Take(MaximumSegmentsToInspect)
            .ToArray();
        if (segments.Length == 0) return Unavailable(currentBucket, "等待更多额度观测");

        var diagnostic = "等待更多额度观测";
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment.Observations.Count < 2)
            {
                diagnostic = segment.StartedAfterReset ? "额度刚重置，等待后续用量" : diagnostic;
                continue;
            }

            var from = segment.From;
            var to = segment.To;
            var delta = to.Window.UsedPercent!.Value - from.Window.UsedPercent!.Value;
            if (delta < CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
            {
                diagnostic = "等待额度比例产生可测变化";
                continue;
            }

            var unassignedKey = (from.FetchedAtUtc, to.FetchedAtUtc);
            if (!unassignedCounts.TryGetValue(unassignedKey, out var unassigned))
            {
                unassigned = await _usageReader.GetUnattributedAntigravityAttemptCountAsync(
                    providerId,
                    accountScopeKey,
                    recognizedModelIds,
                    from.FetchedAtUtc,
                    to.FetchedAtUtc,
                    cancellationToken).ConfigureAwait(false);
                unassignedCounts[unassignedKey] = unassigned;
            }
            if (unassigned > 0)
            {
                diagnostic = "存在无法归类到额度分组的网关调用";
                continue;
            }

            var cost = await _usageReader.GetCompleteAntigravityCostWithPricingAsync(
                providerId,
                accountScopeKey,
                pricing.ModelIds,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                pricing.ByProviderModelId,
                cancellationToken).ConfigureAwait(false);
            if (cost.UnknownAttemptCount > 0)
            {
                diagnostic = "观测区间存在未完整计价的网关调用";
                continue;
            }
            if (cost.KnownCostCny is not > 0m)
            {
                diagnostic = "观测区间没有可计费的网关用量";
                continue;
            }

            var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
                from.Window,
                from.FetchedAtUtc,
                to.Window,
                to.FetchedAtUtc,
                cost.KnownCostCny,
                cost.UnknownAttemptCount,
                segment.Observations.Count);
            if (estimate is null) continue;
            return new(currentBucket.BucketId, estimate.EstimatedCycleLimitCny, "available",
                index == 0 ? null : "历史周期参考");
        }

        return new(currentBucket.BucketId, null, diagnostic, null);
    }

    private static IReadOnlyList<WindowSegment> BuildSegments(
        IReadOnlyList<AntigravityQuotaSnapshot> snapshots,
        string groupId,
        string bucketId,
        int windowMinutes)
    {
        var segments = new List<WindowSegment>();
        var current = new List<WindowObservation>();
        var startedAfterReset = false;
        foreach (var snapshot in snapshots.OrderBy(static item => item.FetchedAtUtc))
        {
            var bucket = snapshot.Groups
                .FirstOrDefault(candidate => string.Equals(candidate.Id, groupId, StringComparison.Ordinal))?.Buckets
                .FirstOrDefault(candidate => string.Equals(candidate.BucketId, bucketId, StringComparison.Ordinal));
            if (bucket is null || bucket.Disabled || bucket.GetRemainingPercent() is not { } remaining || bucket.GetWindowMinutes() != windowMinutes)
            {
                Flush();
                continue;
            }

            var observation = new WindowObservation(
                snapshot.FetchedAtUtc,
                new CodexOAuthUsageWindow(100m - remaining, windowMinutes, bucket.ResetsAtUtc));
            if (current.Count > 0)
            {
                var previous = current[^1];
                if (observation.FetchedAtUtc <= previous.FetchedAtUtc) continue;
                if (!SameMeasurementEpoch(previous.Window, observation.Window))
                {
                    Flush();
                    startedAfterReset = true;
                }
            }
            current.Add(observation);
        }
        Flush();
        return segments;

        void Flush()
        {
            if (current.Count == 0) return;
            segments.Add(new WindowSegment(current.ToArray(), startedAfterReset));
            current.Clear();
            startedAfterReset = false;
        }
    }

    private static bool SameMeasurementEpoch(CodexOAuthUsageWindow left, CodexOAuthUsageWindow right)
    {
        if (left.WindowMinutes != right.WindowMinutes) return false;
        if (left.ResetsAtUtc is { } leftReset && right.ResetsAtUtc is { } rightReset)
            return Math.Abs((leftReset - rightReset).TotalSeconds) < 1;
        return left.ResetsAtUtc is null && right.ResetsAtUtc is null;
    }

    private static FamilyPricing BuildModelPricing(IEnumerable<StoredProviderModel> models)
    {
        var ids = new List<string>();
        var pricing = new Dictionary<string, ProviderModelPricing>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models)
        {
            ids.Add(model.Id);
            ProviderModelPricing? value;
            try
            {
                value = GatewayConfigurationJson.DeserializePricing(model.PricingJson)
                    ?? ModelPricePresets.TryGet(model.UpstreamModelId);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            if (value is not null && HasUsablePricing(value)) pricing[model.Id] = value;
        }
        return new(ids.ToArray(), pricing);
    }

    private static bool HasUsablePricing(ProviderModelPricing pricing)
        => pricing.InputPerMillionTokens is not null ||
           pricing.CachedReadPerMillionTokens is not null ||
           pricing.CacheWritePerMillionTokens is not null ||
           pricing.OutputPerMillionTokens is not null;

    private static AntigravityQuotaBucketEstimate Unavailable(AntigravityQuotaBucket bucket, string status)
        => new(bucket.BucketId, null, status, null);

    private sealed record FamilyPricing(string[] ModelIds, IReadOnlyDictionary<string, ProviderModelPricing> ByProviderModelId);
    private sealed record WindowObservation(DateTimeOffset FetchedAtUtc, CodexOAuthUsageWindow Window);
    private sealed record WindowSegment(IReadOnlyList<WindowObservation> Observations, bool StartedAfterReset)
    {
        public WindowObservation From => Observations[0];
        public WindowObservation To => Observations[^1];
    }
}
