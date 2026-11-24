namespace LLMGateway.Core.OAuth;

/// <summary>
/// 额度推算的数据质量等级。
/// </summary>
public enum QuotaEstimateQuality
{
    /// <summary>
    /// 完整参考：选定区间内用量可完整计价、可准确归属，额度比例变化充分。
    /// </summary>
    Complete,

    /// <summary>
    /// 保守参考：存在缺价、用量缺失、无法归属调用或微小变化，但仍有正数已知成本和有效变化。
    /// </summary>
    Conservative
}

/// <summary>
/// 额度推算过程的审计与质量元数据。
/// </summary>
public sealed record OAuthQuotaEstimateMetadata(
    QuotaEstimateQuality Quality,
    bool IsHistorical,
    decimal ObservedPercentDelta,
    decimal? KnownCostCny,
    int FullyPricedAttemptCount,
    int PartiallyPricedAttemptCount,
    int UnpricedAttemptCount,
    int UnattributedAttemptCount,
    DateTimeOffset ObservedFromUtc,
    DateTimeOffset ObservedToUtc,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Confidence label for the display-only API-equivalent estimate.</summary>
    public string? Confidence { get; init; }

    public static OAuthQuotaEstimateMetadata Empty(DateTimeOffset fromUtc, DateTimeOffset toUtc)
        => new(
            QuotaEstimateQuality.Conservative,
            false,
            0m,
            null,
            0,
            0,
            0,
            0,
            fromUtc,
            toUtc,
            Array.Empty<string>());
}
