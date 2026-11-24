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
        var ambiguousFamilies = current.Groups
            .Where(group => group.ModelFamily is not null)
            .GroupBy(group => group.ModelFamily!, StringComparer.Ordinal)
            .Where(groups => groups.Count() > 1)
            .Select(static groups => groups.Key)
            .ToHashSet(StringComparer.Ordinal);

        var groups = new List<AntigravityQuotaGroup>(current.Groups.Count);
        foreach (var group in current.Groups)
        {
            var buckets = new List<AntigravityQuotaBucket>(group.Buckets.Count);
            foreach (var bucket in group.Buckets)
            {
                var estimate = await EstimateBucketAsync(
                    providerId,
                    accountScopeKey,
                    current,
                    group,
                    bucket,
                    snapshots,
                    modelFamilies,
                    ambiguousFamilies,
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
        AntigravityQuotaSnapshot current,
        AntigravityQuotaGroup group,
        AntigravityQuotaBucket currentBucket,
        IReadOnlyList<AntigravityQuotaSnapshot> snapshots,
        IReadOnlyDictionary<string, FamilyPricing> modelFamilies,
        IReadOnlySet<string> ambiguousFamilies,
        CancellationToken cancellationToken)
    {
        if (currentBucket.Disabled) return Unavailable(currentBucket, "此额度窗口当前不可用");
        if (currentBucket.GetRemainingPercent() is null) return Unavailable(currentBucket, "额度比例未知");
        if (accountScopeKey is null) return Unavailable(currentBucket, "Google 账号身份未核实，无法推算");
        if (group.ModelFamily is not { } family) return Unavailable(currentBucket, "额度分组无法映射到模型族");
        if (ambiguousFamilies.Contains(family)) return Unavailable(currentBucket, "同一模型族存在多个额度分组，无法唯一归集网关调用");
        if (string.IsNullOrWhiteSpace(current.PlanType)) return Unavailable(currentBucket, "当前套餐信息未知，无法比较额度周期");
        if (!modelFamilies.TryGetValue(family, out var pricing) || pricing.ModelIds.Length == 0)
            return Unavailable(currentBucket, "没有可归入此额度分组的网关模型");
        var windowMinutes = currentBucket.GetWindowMinutes();
        if (windowMinutes is null) return Unavailable(currentBucket, "额度周期无法识别");

        var segmentResult = BuildSegments(snapshots, current.PlanType, group, currentBucket, windowMinutes.Value);
        if (segmentResult.Diagnostic is { } matchDiagnostic)
            return Unavailable(currentBucket, matchDiagnostic);

        var segments = segmentResult.Segments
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
                diagnostic = segment.ResetBoundaryUnavailable
                    ? "重置时间缺失或已过期，无法确认同一额度周期"
                    : segment.StartedAfterReset ? "额度周期发生变化，等待新周期用量" : diagnostic;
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
                pricing.ModelIds,
                cancellationToken).ConfigureAwait(false);

            var otherGroupAttemptCount = await CountOtherKnownGroupAttemptsAsync(
                providerId,
                accountScopeKey,
                family,
                modelFamilies,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                cancellationToken).ConfigureAwait(false);
            var targetUnpricedCount = evidence.UnpricedAttemptCount;
            var targetUnattributedCount = Math.Max(0, evidence.UnattributedAttemptCount - otherGroupAttemptCount);
            var targetCompleteness = await _usageReader.GetCompleteAntigravityCostWithPricingAsync(
                providerId,
                accountScopeKey,
                pricing.ModelIds,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                pricing.ByProviderModelId,
                cancellationToken).ConfigureAwait(false);
            var unreportedDimensionCount = Math.Max(
                0,
                targetCompleteness.UnknownAttemptCount - targetUnpricedCount - evidence.PartiallyPricedAttemptCount);
            var partiallyPricedAttemptCount = evidence.PartiallyPricedAttemptCount + unreportedDimensionCount;
            var fullyPricedAttemptCount = Math.Max(0, evidence.FullyPricedAttemptCount - unreportedDimensionCount);

            if (evidence.KnownCostCny is not > 0m)
            {
                if (targetUnattributedCount > 0)
                {
                    diagnostic = "存在无法归类到额度分组的网关调用";
                }
                else if (targetUnpricedCount > 0 || evidence.PartiallyPricedAttemptCount > 0)
                {
                    diagnostic = targetUnpricedCount > 0 || partiallyPricedAttemptCount > 0
                        ? "观测区间存在未完整计价的当前额度组调用"
                        : "观测区间只有其他已知额度组调用";
                }
                else if (otherGroupAttemptCount > 0)
                {
                    diagnostic = "观测区间只有其他已知额度组调用";
                }
                else
                {
                    diagnostic = "观测区间没有可计费的网关用量";
                }
                continue;
            }

            var warnings = evidence.Warnings
                .Where(warning =>
                    (targetUnpricedCount > 0 || warning is not ("model_pricing_missing" or "unpriced_attempt_detected")) &&
                    (targetUnattributedCount > 0 || warning != "unrecognized_model_family_usage"))
                .ToList();
            if (otherGroupAttemptCount > 0)
            {
                warnings.Add($"other_known_quota_group_attempts_excluded:{otherGroupAttemptCount}");
            }
            if (unreportedDimensionCount > 0)
            {
                warnings.Add("usage_dimensions_incomplete");
            }
            if (delta < CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
            {
                warnings.Add("small_observed_delta");
            }

            var nonOtherGroupWarnings = warnings.Where(static warning =>
                !warning.StartsWith("other_known_quota_group_attempts_excluded:", StringComparison.Ordinal));
            var hasCompleteEvidence = partiallyPricedAttemptCount == 0 &&
                                      targetUnpricedCount == 0 &&
                                      targetUnattributedCount == 0 &&
                                      !nonOtherGroupWarnings.Any();
            var asOfUtc = DateTimeOffset.UtcNow;
            var observationAge = asOfUtc - to.FetchedAtUtc;
            var resetElapsed = currentBucket.ResetsAtUtc is { } resetAt && resetAt <= asOfUtc;
            if (resetElapsed) warnings.Add("quota_reset_boundary_passed_or_unknown");
            var sameCurrentEpoch = OAuthQuotaReferenceCalculator.SameMeasurementEpoch(
                segment.To.Window.WindowMinutes,
                segment.To.Window.ResetsAtUtc,
                windowMinutes,
                currentBucket.ResetsAtUtc);
            var isHistorical = index > 0 ||
                               observationAge > TimeSpan.FromMinutes(5) ||
                               resetElapsed ||
                               currentBucket.ResetsAtUtc is null ||
                               !sameCurrentEpoch ||
                               segment.To.ResetBoundaryUnavailable;
            if (observationAge > TimeSpan.FromMinutes(5)) warnings.Add("quota_observation_older_than_5_minutes");
            if (currentBucket.ResetsAtUtc is null || !sameCurrentEpoch || segment.To.ResetBoundaryUnavailable)
                warnings.Add("quota_reset_boundary_passed_or_unknown");

            var quality = (hasCompleteEvidence &&
                           !isHistorical &&
                           delta >= CodexOAuthQuotaEstimator.MinimumObservedPercentDelta)
                ? QuotaEstimateQuality.Complete
                : QuotaEstimateQuality.Conservative;

            var metadata = new OAuthQuotaEstimateMetadata(
                quality,
                isHistorical,
                decimal.Round(delta, 2, MidpointRounding.AwayFromZero),
                evidence.KnownCostCny,
                fullyPricedAttemptCount,
                partiallyPricedAttemptCount,
                targetUnpricedCount,
                targetUnattributedCount,
                from.FetchedAtUtc,
                to.FetchedAtUtc,
                warnings);

            var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
                from.Window,
                from.FetchedAtUtc,
                to.Window,
                to.FetchedAtUtc,
                evidence.KnownCostCny,
                targetUnpricedCount + partiallyPricedAttemptCount + targetUnattributedCount +
                evidence.BoundaryExcludedAttemptCount + evidence.MissingFinishedAtAttemptCount,
                segment.Observations.Count,
                minimumObservedPercentDelta: CodexOAuthQuotaEstimator.LowThresholdObservedPercentDelta,
                metadata: metadata);

            if (estimate is null) continue;

            metadata = metadata with { Confidence = estimate.Confidence };
            estimate = estimate with { Metadata = metadata };

            string? referenceText = isHistorical ? "历史周期参考" : null;
            if (quality == QuotaEstimateQuality.Conservative)
            {
                referenceText = isHistorical ? "历史·低置信度参考" : "低置信度参考";
            }

            return new(currentBucket.BucketId, estimate.EstimatedCycleLimitCny, "available",
                referenceText, metadata);
        }

        return new(currentBucket.BucketId, null, diagnostic, null, null);
    }

    private async Task<int> CountOtherKnownGroupAttemptsAsync(
        string providerId,
        string accountScopeKey,
        string targetFamily,
        IReadOnlyDictionary<string, FamilyPricing> modelFamilies,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken)
    {
        var otherFamilies = modelFamilies
            .Where(pair => !string.Equals(pair.Key, targetFamily, StringComparison.Ordinal))
            .Select(static pair => pair.Value)
            .ToArray();
        var modelIds = otherFamilies
            .SelectMany(static pricing => pricing.ModelIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (modelIds.Length == 0) return 0;

        var pricingByModelId = otherFamilies
            .SelectMany(static pricing => pricing.ByProviderModelId)
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var evidence = await _usageReader.GetCompleteAntigravityCostWithPricingAsync(
            providerId,
            accountScopeKey,
            modelIds,
            fromUtc,
            toUtc,
            pricingByModelId,
            cancellationToken).ConfigureAwait(false);
        return evidence.KnownAttemptCount + evidence.UnknownAttemptCount;
    }

    private static SegmentBuildResult BuildSegments(
        IReadOnlyList<AntigravityQuotaSnapshot> snapshots,
        string planType,
        AntigravityQuotaGroup group,
        AntigravityQuotaBucket currentBucket,
        int windowMinutes)
    {
        var segments = new List<WindowSegment>();
        var currentSegment = new List<WindowObservation>();
        var sawDifferentPlan = false;
        var sawResetBoundaryUnavailable = false;
        DateTimeOffset? lastFetchedAtUtc = null;

        void FlushSegment(bool resetBoundaryUnavailable = false)
        {
            if (currentSegment.Count == 0) return;
            segments.Add(new WindowSegment(currentSegment.ToArray(), segments.Count > 0, resetBoundaryUnavailable));
            currentSegment.Clear();
        }

        foreach (var snapshot in snapshots.OrderBy(static item => item.FetchedAtUtc))
        {
            if (lastFetchedAtUtc is { } previousSnapshotAt && snapshot.FetchedAtUtc <= previousSnapshotAt)
            {
                continue;
            }
            lastFetchedAtUtc = snapshot.FetchedAtUtc;

            if (!string.Equals(snapshot.PlanType?.Trim(), planType.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                sawDifferentPlan = true;
                FlushSegment();
                continue;
            }

            var match = MatchHistoricalBucket(snapshot, group, currentBucket, windowMinutes);
            if (match.IsAmbiguous)
            {
                return new([], "历史中存在多个可能的额度分组，无法安全推算");
            }
            var bucket = match.Bucket;
            if (bucket is null || bucket.Disabled || bucket.GetExactRemainingPercent() is null || bucket.GetWindowMinutes() != windowMinutes)
            {
                continue;
            }

            var usedPercent = bucket.GetExactUsedPercent()!.Value;
            var resetBoundaryUnavailable = bucket.ResetsAtUtc is not { } resetAt || snapshot.FetchedAtUtc >= resetAt;
            var observation = new WindowObservation(
                snapshot.FetchedAtUtc,
                new CodexOAuthUsageWindow(usedPercent, windowMinutes, bucket.ResetsAtUtc),
                resetBoundaryUnavailable);

            if (resetBoundaryUnavailable)
            {
                sawResetBoundaryUnavailable = true;
                FlushSegment(resetBoundaryUnavailable: true);
                segments.Add(new WindowSegment([observation], segments.Count > 0, true));
                continue;
            }

            if (currentSegment.Count > 0)
            {
                var previous = currentSegment[^1];
                var sameEpoch = OAuthQuotaReferenceCalculator.SameMeasurementEpoch(
                    previous.Window.WindowMinutes,
                    previous.Window.ResetsAtUtc,
                    observation.Window.WindowMinutes,
                    observation.Window.ResetsAtUtc);
                if (!sameEpoch || usedPercent < previous.Window.UsedPercent)
                {
                    FlushSegment();
                }
            }
            currentSegment.Add(observation);
        }

        FlushSegment();
        string? diagnostic = null;
        if (segments.Count == 0 && sawDifferentPlan)
            diagnostic = "历史套餐与当前套餐不同，等待同套餐观测";
        else if (segments.Count == 0 && sawResetBoundaryUnavailable)
            diagnostic = "重置时间缺失或已过期，无法确认同一额度周期";
        return new(segments, diagnostic);
    }

    private static BucketMatch MatchHistoricalBucket(
        AntigravityQuotaSnapshot snapshot,
        AntigravityQuotaGroup currentGroup,
        AntigravityQuotaBucket currentBucket,
        int windowMinutes)
    {
        if (!string.IsNullOrWhiteSpace(currentGroup.SourceGroupId))
        {
            var sourceGroups = snapshot.Groups
                .Where(candidate => string.Equals(candidate.SourceGroupId, currentGroup.SourceGroupId, StringComparison.Ordinal))
                .ToArray();
            if (sourceGroups.Length > 0)
            {
                if (sourceGroups.Any(candidate => !HasCompatibleFamily(candidate, currentGroup)))
                    return new(null, false);

            var sourceMatches = FindBucketMatches(
                    sourceGroups,
                currentBucket,
                windowMinutes);
            if (sourceMatches.Count == 1) return new(sourceMatches[0], false);
            if (sourceMatches.Count > 1) return new(null, true);
                return new(null, false);
            }
        }

        var stableMatches = FindBucketMatches(
            snapshot.Groups.Where(candidate =>
                string.Equals(candidate.Id, currentGroup.Id, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(currentGroup.SourceGroupId) ||
                 string.IsNullOrWhiteSpace(candidate.SourceGroupId) ||
                 string.Equals(candidate.SourceGroupId, currentGroup.SourceGroupId, StringComparison.Ordinal)) &&
                HasCompatibleFamily(candidate, currentGroup)),
            currentBucket,
            windowMinutes);
        return stableMatches.Count switch
        {
            1 => new(stableMatches[0], false),
            > 1 => new(null, true),
            _ => new(null, false)
        };
    }

    private static IReadOnlyList<AntigravityQuotaBucket> FindBucketMatches(
        IEnumerable<AntigravityQuotaGroup> groups,
        AntigravityQuotaBucket currentBucket,
        int windowMinutes)
        => groups
            .SelectMany(static candidate => candidate.Buckets)
            .Where(candidate =>
                string.Equals(candidate.BucketId, currentBucket.BucketId, StringComparison.Ordinal) &&
                candidate.GetWindowMinutes() == windowMinutes)
            .ToArray();

    private static bool HasCompatibleFamily(AntigravityQuotaGroup candidate, AntigravityQuotaGroup current)
        => candidate.ModelFamily is null || current.ModelFamily is null ||
           string.Equals(candidate.ModelFamily, current.ModelFamily, StringComparison.Ordinal);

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

    private sealed record BucketMatch(AntigravityQuotaBucket? Bucket, bool IsAmbiguous);
    private sealed record SegmentBuildResult(IReadOnlyList<WindowSegment> Segments, string? Diagnostic = null);
    private sealed record FamilyPricing(string[] ModelIds, IReadOnlyDictionary<string, ProviderModelPricing> ByProviderModelId);
    private sealed record WindowObservation(DateTimeOffset FetchedAtUtc, CodexOAuthUsageWindow Window, bool ResetBoundaryUnavailable);
    private sealed record WindowSegment(IReadOnlyList<WindowObservation> Observations, bool StartedAfterReset, bool ResetBoundaryUnavailable)
    {
        public WindowObservation From => Observations[0];
        public WindowObservation To => Observations[^1];
    }
}
