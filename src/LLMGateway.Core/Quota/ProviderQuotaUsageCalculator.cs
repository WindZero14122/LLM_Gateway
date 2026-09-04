namespace LLMGateway.Core.Quota;

/// <summary>
/// 一个时间窗口内某供应商的估算成本聚合。遵守 SumOrUnknown 原则：
/// 跳过未知项只累计已知项，全部不可知才返回 null；未知次数单独暴露用于「估算不完整」提示。
/// </summary>
public sealed record ProviderCostAggregate(decimal? KnownCostCny, int KnownAttemptCount, int UnknownAttemptCount)
{
    public static ProviderCostAggregate Empty { get; } = new(null, 0, 0);
}

/// <summary>轻量读取器：只取供应商窗口内的成本聚合，不加载完整请求/尝试对象。</summary>
public interface IProviderQuotaUsageReader
{
    Task<ProviderCostAggregate> GetCostAsync(
        string providerId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default);
}

/// <summary>单个限额方案在当前窗口的用量计算结果。</summary>
public sealed record QuotaUsageComputation(
    decimal? KnownUsedCny,
    int UnknownAttemptCount,
    bool BaselineApplied,
    DateTimeOffset EffectiveWindowStartUtc);

/// <summary>
/// 限额参考用量计算：纯函数，UI 与存储无关，所有周期/校准边界都可独立测试。
/// 校准语义 = 重新设定统计起点与该时刻的已用额度，不是对既有结果加减偏移量。
/// </summary>
public static class ProviderQuotaUsageCalculator
{
    public static QuotaUsageComputation Compute(
        ProviderQuotaPlan plan,
        ProviderQuotaWindow window,
        ProviderCostAggregate windowCost,
        ProviderCostAggregate baselineTailCost,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(windowCost);
        ArgumentNullException.ThrowIfNull(baselineTailCost);

        // 校准起点仍在当前窗口内：以校准额度为初始值，只累计起点之后的新增成本。
        // 起点早于窗口开始 = 周期已重置 / 已移出滚动窗口，校准整体失效；
        // 起点晚于当前时刻 = 尚未生效，暂按周期自动统计。
        if (ProviderQuotaWindowCalculator.IsBaselineActive(plan, window, nowUtc))
        {
            var baseline = plan.Baseline!;
            var tailKnown = baselineTailCost.KnownCostCny ?? 0m;
            return new(
                baseline.InitialUsedCny + tailKnown,
                baselineTailCost.UnknownAttemptCount,
                true,
                baseline.StartedAtUtc);
        }

        return new(windowCost.KnownCostCny, windowCost.UnknownAttemptCount, false, window.FromUtc);
    }

    /// <summary>圆环颜色：&lt;50% 绿、50-80% 黄、≥80% 红；无法估算为灰。用未取整百分比判断，避免 49.96% 因取整提前变黄。</summary>
    public static QuotaRingState GetRingState(decimal? knownUsedCny, decimal? limitCny)
    {
        if (knownUsedCny is not { } used || limitCny is not { } limit || limit <= 0m)
        {
            return QuotaRingState.Unknown;
        }

        var percent = used * 100m / limit;
        return percent switch
        {
            < 50m => QuotaRingState.Green,
            < 80m => QuotaRingState.Yellow,
            _ => QuotaRingState.Red
        };
    }

    /// <summary>圆环扫过比例（0-1）；超过 100% 按满圈绘制，真实百分比仍单独展示。</summary>
    public static double GetSweepFraction(decimal? knownUsedCny, decimal? limitCny)
    {
        if (knownUsedCny is not { } used || limitCny is not { } limit || limit <= 0m)
        {
            return 0d;
        }

        return Math.Clamp((double)(used / limit), 0d, 1d);
    }

    /// <summary>已用百分比（1 位小数）。额度缺失或已用量未知时返回 null，绝不伪造 0。</summary>
    public static decimal? GetUsedPercent(decimal? knownUsedCny, decimal? limitCny)
    {
        if (knownUsedCny is not { } used || limitCny is not { } limit || limit <= 0m)
        {
            return null;
        }

        // ToEven 与「62.35% → 62.4%、37.65% → 37.6%」的展示约定一致。
        return decimal.Round(used * 100m / limit, 1, MidpointRounding.ToEven);
    }
}
