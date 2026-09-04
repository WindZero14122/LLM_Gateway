using LLMGateway.Core.Quota;

namespace LLMGateway.Tests;

public sealed class ProviderQuotaUsageCalculatorTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 9, 4, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Anchor.AddHours(3.5); // 08:30Z

    private static ProviderQuotaWindow Window(ProviderQuotaPlan plan)
        => ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

    [Fact]
    public void Without_baseline_uses_window_cost()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, Anchor, null);
        var window = Window(plan);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(62.35m, 2, 1), ProviderCostAggregate.Empty, Now);

        Assert.Equal(62.35m, compute.KnownUsedCny);
        Assert.Equal(1, compute.UnknownAttemptCount);
        Assert.False(compute.BaselineApplied);
        Assert.Equal(window.FromUtc, compute.EffectiveWindowStartUtc);
    }

    [Fact]
    public void Baseline_inside_window_replaces_history_with_initial_value()
    {
        var baselineStart = Anchor.AddHours(1);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, Anchor,
            new ProviderQuotaBaseline(baselineStart, 35m));
        var window = Window(plan);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(999m, 9, 9), new ProviderCostAggregate(8.5m, 2, 1), Now);

        // 校准 = 设定统计起点：¥35.00 + 起点之后的新增 ¥8.50，窗口内更早的 ¥999 不参与。
        Assert.Equal(43.5m, compute.KnownUsedCny);
        Assert.Equal(1, compute.UnknownAttemptCount);
        Assert.True(compute.BaselineApplied);
        Assert.Equal(baselineStart, compute.EffectiveWindowStartUtc);
    }

    [Fact]
    public void Expired_baseline_is_ignored_after_period_reset()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, Anchor,
            new ProviderQuotaBaseline(Anchor.AddHours(-1), 35m));

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, Window(plan), new ProviderCostAggregate(12m, 1, 0), new ProviderCostAggregate(35m, 1, 0), Now);

        Assert.Equal(12m, compute.KnownUsedCny);
        Assert.False(compute.BaselineApplied);
    }

    [Fact]
    public void Future_baseline_is_ignored_until_reached()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, Anchor,
            new ProviderQuotaBaseline(Now.AddMinutes(10), 35m));

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, Window(plan), new ProviderCostAggregate(7m, 1, 0), new ProviderCostAggregate(35m, 1, 0), Now);

        Assert.Equal(7m, compute.KnownUsedCny);
        Assert.False(compute.BaselineApplied);
    }

    [Fact]
    public void Baseline_with_no_known_tail_keeps_initial_as_known()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Rolling, 100m, null,
            new ProviderQuotaBaseline(Now.AddMinutes(-30), 20m));

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, Window(plan), new ProviderCostAggregate(null, 0, 4), new ProviderCostAggregate(null, 0, 2), Now);

        Assert.Equal(20m, compute.KnownUsedCny);
        Assert.Equal(2, compute.UnknownAttemptCount);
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
