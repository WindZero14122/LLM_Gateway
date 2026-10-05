using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Quota;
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
                    cancellationToken).ConfigureAwait(false);
                buckets.Add(bucket with
                {
                    EstimatedAmountCny = estimate.AmountCny,
                    EstimateStatus = estimate.Status,
                    EstimateReference = estimate.Reference,
                    EstimateMetadata = estimate.Metadata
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
            if (delta < CodexOAuthQuotaEstimator.LowThresholdObservedPercentDelta)
            {
                diagnostic = "等待额度比例产生可测变化";
                continue;
            }

            var evidence = await _usageReader.ReadQuotaPricingEvidenceAsync(
                providerId,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                pricing.ByProviderModelId,
                accountScopeKey,
                recognizedModelIds,
                cancellationToken).ConfigureAwait(false);

            if (evidence.KnownCostCny <= 0m)
            {
                if (evidence.UnattributedAttemptCount > 0)
                {
                    diagnostic = "存在无法归类到额度分组的网关调用";
                }
                else if (evidence.UnpricedAttemptCount > 0 || evidence.PartiallyPricedAttemptCount > 0)
                {
                    diagnostic = "观测区间存在未完整计价的网关调用";
                }
                else
                {
                    diagnostic = "观测区间没有可计费的网关用量";
                }
                continue;
            }

            var warnings = new List<string>(evidence.Warnings);
            if (delta < CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
            {
                warnings.Add("small_observed_delta");
            }

            var isHistorical = index > 0;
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
                evidence.UnpricedAttemptCount + evidence.PartiallyPricedAttemptCount + evidence.UnattributedAttemptCount,
                segment.Observations.Count,
                minimumObservedPercentDelta: CodexOAuthQuotaEstimator.LowThresholdObservedPercentDelta,
                metadata: metadata);

            if (estimate is null) continue;

            string? referenceText = isHistorical ? "历史周期参考" : null;
            if (quality == QuotaEstimateQuality.Conservative)
            {
                referenceText = isHistorical ? "历史参考·保守" : "保守参考";
            }

            return new(currentBucket.BucketId, estimate.EstimatedCycleLimitCny, "available",
                referenceText, metadata);
        }

        return new(currentBucket.BucketId, null, diagnostic, null, null);
    }

    private static IReadOnlyList<WindowSegment> BuildSegments(
        IReadOnlyList<AntigravityQuotaSnapshot> snapshots,
        string groupId,
        string bucketId,
        int windowMinutes)
    {
        var segments = new List<WindowSegment>();
        var candidates = new List<(DateTimeOffset FetchedAtUtc, AntigravityQuotaBucket Bucket)>();

        foreach (var snapshot in snapshots.OrderBy(static item => item.FetchedAtUtc))
        {
            var bucket = snapshot.Groups
                .FirstOrDefault(candidate => string.Equals(candidate.Id, groupId, StringComparison.Ordinal))?.Buckets
                .FirstOrDefault(candidate => string.Equals(candidate.BucketId, bucketId, StringComparison.Ordinal));
            if (bucket is null || bucket.Disabled || bucket.GetExactRemainingPercent() is null || bucket.GetWindowMinutes() != windowMinutes)
            {
                continue;
            }
            candidates.Add((snapshot.FetchedAtUtc, bucket));
        }

        if (candidates.Count == 0) return segments;

        var rawSegments = OAuthQuotaReferenceCalculator.SplitIntoSegments(
            candidates,
            item => (item.Bucket.GetExactUsedPercent()!.Value, item.Bucket.GetWindowMinutes(), item.Bucket.ResetsAtUtc, item.FetchedAtUtc));

        var startedAfterReset = false;
        foreach (var raw in rawSegments)
        {
            var observations = raw.Select(r => new WindowObservation(
                r.FetchedAtUtc,
                new CodexOAuthUsageWindow(r.Bucket.GetExactUsedPercent()!.Value, windowMinutes, r.Bucket.ResetsAtUtc))).ToArray();
            segments.Add(new WindowSegment(observations, startedAfterReset));
            startedAfterReset = true;
        }

        return segments;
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
        => new(bucket.BucketId, null, status, null, null);

    private sealed record FamilyPricing(string[] ModelIds, IReadOnlyDictionary<string, ProviderModelPricing> ByProviderModelId);
    private sealed record WindowObservation(DateTimeOffset FetchedAtUtc, CodexOAuthUsageWindow Window);
    private sealed record WindowSegment(IReadOnlyList<WindowObservation> Observations, bool StartedAfterReset)
    {
        public WindowObservation From => Observations[0];
        public WindowObservation To => Observations[^1];
    }
}
