namespace LLMGateway.Core.Quota;

using LLMGateway.Core.OAuth;

/// <summary>
/// 额度推算专用的分项用量与成本证据。
/// </summary>
public sealed record QuotaPricingEvidence(
    decimal? KnownCostCny,
    int FullyPricedAttemptCount,
    int PartiallyPricedAttemptCount,
    int UnpricedAttemptCount,
    int UnattributedAttemptCount,
    IReadOnlyList<string> Warnings)
{
    public static QuotaPricingEvidence Empty { get; } = new(null, 0, 0, 0, 0, Array.Empty<string>());

    public int BoundaryExcludedAttemptCount { get; init; }

    public int MissingFinishedAtAttemptCount { get; init; }

    public QuotaEstimateQuality Quality =>
        (PartiallyPricedAttemptCount == 0 && UnpricedAttemptCount == 0 && UnattributedAttemptCount == 0 && Warnings.Count == 0)
            ? QuotaEstimateQuality.Complete
            : QuotaEstimateQuality.Conservative;
}
