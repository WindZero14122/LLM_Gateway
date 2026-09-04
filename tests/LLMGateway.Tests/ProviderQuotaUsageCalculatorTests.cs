using LLMGateway.Core.Quota;

namespace LLMGateway.Tests;

public sealed class ProviderQuotaUsageCalculatorTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 9, 4, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Anchor.AddHours(3.5); // 08:30Z

    [Fact]
    public void Without_baseline_uses_window_cost()
    {
        var plan = new ProviderQuotaPlan(true, 100m, null);
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(62.35m, 2, 1), Now);

        Assert.Equal(62.35m, compute.KnownUsedCny);
        Assert.Equal(1, compute.UnknownAttemptCount);
        Assert.False(compute.BaselineApplied);
        Assert.Equal(window.FromUtc, compute.EffectiveWindowStartUtc);
    }

    [Fact]
    public void Baseline_anchors_window_and_adds_initial_value()
    {
        var baselineStart = Anchor.AddHours(1);
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(baselineStart, 35m));
        // 校准起点兼任锚点：窗口从起点开始，windowCost 就是起点之后的新增成本。
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);
        Assert.Equal(baselineStart, window.FromUtc);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(8.5m, 2, 1), Now);

        // 校准 = 设定统计起点：¥35.00 + 起点之后的新增 ¥8.50。
        Assert.Equal(43.5m, compute.KnownUsedCny);
        Assert.Equal(1, compute.UnknownAttemptCount);
        Assert.True(compute.BaselineApplied);
        Assert.Equal(baselineStart, compute.EffectiveWindowStartUtc);
    }

    [Fact]
    public void Expired_baseline_is_ignored_after_period_reset()
    {
        // 起点 5.5 小时前：第一个 5 小时窗口已结束，进入第二个窗口 → 初始额度失效。
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-5.5), 35m));
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

        Assert.Equal(Now.AddHours(-0.5), window.FromUtc);
        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(12m, 1, 0), Now);

        Assert.Equal(12m, compute.KnownUsedCny);
        Assert.False(compute.BaselineApplied);
    }

    [Fact]
    public void Future_baseline_is_ignored_until_reached()
    {
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddMinutes(10), 35m));
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(7m, 1, 0), Now);

        Assert.Equal(7m, compute.KnownUsedCny);
        Assert.False(compute.BaselineApplied);
    }

    [Fact]
    public void Baseline_with_no_known_tail_keeps_initial_as_known()
    {
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddMinutes(-30), 20m));
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(null, 0, 4), Now);

        Assert.Equal(20m, compute.KnownUsedCny);
        Assert.Equal(4, compute.UnknownAttemptCount);
        Assert.True(compute.BaselineApplied);
    }

    [Fact]
    public void Ring_state_boundaries_follow_design()
    {
        Assert.Equal(QuotaRingState.Green, ProviderQuotaUsageCalculator.GetRingState(49.99m, 100m));
        Assert.Equal(QuotaRingState.Yellow, ProviderQuotaUsageCalculator.GetRingState(50m, 100m));
        Assert.Equal(QuotaRingState.Yellow, ProviderQuotaUsageCalculator.GetRingState(79.9m, 100m));
        Assert.Equal(QuotaRingState.Red, ProviderQuotaUsageCalculator.GetRingState(80m, 100m));
        Assert.Equal(QuotaRingState.Red, ProviderQuotaUsageCalculator.GetRingState(128.4m, 100m));
        Assert.Equal(QuotaRingState.Unknown, ProviderQuotaUsageCalculator.GetRingState(null, 100m));
        Assert.Equal(QuotaRingState.Unknown, ProviderQuotaUsageCalculator.GetRingState(62.35m, null));
    }

    [Fact]
    public void Sweep_fraction_clamps_over_limit_to_full_ring()
    {
        Assert.Equal(0.6235d, ProviderQuotaUsageCalculator.GetSweepFraction(62.35m, 100m), 6);
        Assert.Equal(1d, ProviderQuotaUsageCalculator.GetSweepFraction(128.4m, 100m), 6);
        Assert.Equal(0d, ProviderQuotaUsageCalculator.GetSweepFraction(null, 100m), 6);
    }

    [Fact]
    public void Used_percent_matches_display_convention()
    {
        // 展示约定：¥62.35 / ¥100 → 62.4%，剩余 37.6%；ToEven 与示例一致。
        Assert.Equal(62.4m, ProviderQuotaUsageCalculator.GetUsedPercent(62.35m, 100m));
        Assert.Equal(37.6m, ProviderQuotaUsageCalculator.GetUsedPercent(37.65m, 100m));
        Assert.Equal(128.4m, ProviderQuotaUsageCalculator.GetUsedPercent(128.4m, 100m));
        Assert.Null(ProviderQuotaUsageCalculator.GetUsedPercent(null, 100m));
        Assert.Null(ProviderQuotaUsageCalculator.GetUsedPercent(10m, 0m));
    }
}
