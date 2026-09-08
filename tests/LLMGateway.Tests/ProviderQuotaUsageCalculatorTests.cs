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
            plan, window, new ProviderCostAggregate(62.35m, 2, 1), ProviderCostAggregate.Empty, Now);

        Assert.Equal(62.35m, compute.KnownUsedCny);
        Assert.Equal(1, compute.UnknownAttemptCount);
        Assert.False(compute.BaselineApplied);
        Assert.Equal(window.FromUtc, compute.EffectiveWindowStartUtc);
    }

    [Fact]
    public void Current_usage_calibration_does_not_recount_history_before_calibration()
    {
        var calibrationAt = Now.AddHours(-1);
        var plan = new ProviderQuotaPlan(true, 100m,
            new ProviderQuotaBaseline(Anchor, 35m, calibrationAt));
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);
        Assert.Equal(Anchor, window.FromUtc);

        // windowCost 包含整期历史；calibrationTailCost 只包含校准时刻之后的新增 ¥8.50。
        var compute = ProviderQuotaUsageCalculator.Compute(
            plan,
            window,
            new ProviderCostAggregate(999m, 9, 9),
            new ProviderCostAggregate(8.5m, 2, 1),
            Now);

        Assert.Equal(43.5m, compute.KnownUsedCny);
        Assert.Equal(1, compute.UnknownAttemptCount);
        Assert.True(compute.BaselineApplied);
        Assert.Equal(calibrationAt, compute.EffectiveWindowStartUtc);
    }

    [Fact]
    public void Expired_baseline_is_ignored_after_period_reset()
    {
        // 起点 5.5 小时前：第一个 5 小时窗口已结束，进入第二个窗口 → 校准值失效。
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-5.5), 35m));
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

        Assert.Equal(Now.AddHours(-0.5), window.FromUtc);
        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(12m, 1, 0), ProviderCostAggregate.Empty, Now);

        Assert.Equal(12m, compute.KnownUsedCny);
        Assert.False(compute.BaselineApplied);
    }

    [Fact]
    public void Future_baseline_is_ignored_until_reached()
    {
        var future = Now.AddMinutes(10);
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(future, 35m, future));
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(7m, 1, 0), ProviderCostAggregate.Empty, Now);

        Assert.Equal(7m, compute.KnownUsedCny);
        Assert.False(compute.BaselineApplied);
    }

    [Fact]
    public void Current_usage_calibration_with_unknown_tail_keeps_known_value()
    {
        var plan = new ProviderQuotaPlan(true, 100m,
            new ProviderQuotaBaseline(Now.AddMinutes(-30), 20m, Now.AddMinutes(-30)));
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, Now);

        var compute = ProviderQuotaUsageCalculator.Compute(
            plan, window, new ProviderCostAggregate(999m, 9, 9), new ProviderCostAggregate(null, 0, 4), Now);

        Assert.Equal(20m, compute.KnownUsedCny);
        Assert.Equal(4, compute.UnknownAttemptCount);
        Assert.True(compute.BaselineApplied);
    }

    [Fact]
    public void Remaining_ring_state_boundaries_follow_design()
    {
        Assert.Equal(QuotaRingState.Green, ProviderQuotaUsageCalculator.GetRemainingRingState(0m, 100m));
        Assert.Equal(QuotaRingState.Green, ProviderQuotaUsageCalculator.GetRemainingRingState(49m, 100m));
        Assert.Equal(QuotaRingState.Yellow, ProviderQuotaUsageCalculator.GetRemainingRingState(50m, 100m));
        Assert.Equal(QuotaRingState.Yellow, ProviderQuotaUsageCalculator.GetRemainingRingState(79m, 100m));
        Assert.Equal(QuotaRingState.Red, ProviderQuotaUsageCalculator.GetRemainingRingState(80m, 100m));
        Assert.Equal(QuotaRingState.Red, ProviderQuotaUsageCalculator.GetRemainingRingState(128.4m, 100m));
        Assert.Equal(QuotaRingState.Unknown, ProviderQuotaUsageCalculator.GetRemainingRingState(null, 100m));
        Assert.Equal(QuotaRingState.Unknown, ProviderQuotaUsageCalculator.GetRemainingRingState(62.35m, null));
    }

    [Fact]
    public void Remaining_sweep_fraction_clamps_to_zero_and_full_ring()
    {
        Assert.Equal(1d, ProviderQuotaUsageCalculator.GetRemainingSweepFraction(0m, 100m), 6);
        Assert.Equal(0.3765d, ProviderQuotaUsageCalculator.GetRemainingSweepFraction(62.35m, 100m), 6);
        Assert.Equal(0d, ProviderQuotaUsageCalculator.GetRemainingSweepFraction(128.4m, 100m), 6);
        Assert.Equal(0d, ProviderQuotaUsageCalculator.GetRemainingSweepFraction(null, 100m), 6);
    }

    [Fact]
    public void Remaining_percent_matches_display_convention()
    {
        // 圆环改为剩余口径：¥62.35 / ¥100 → 剩余 37.6%。
        Assert.Equal(37.6m, ProviderQuotaUsageCalculator.GetRemainingPercent(62.35m, 100m));
        Assert.Equal(0m, ProviderQuotaUsageCalculator.GetRemainingPercent(128.4m, 100m));
        Assert.Equal(100m, ProviderQuotaUsageCalculator.GetRemainingPercent(0m, 100m));
        Assert.Null(ProviderQuotaUsageCalculator.GetRemainingPercent(null, 100m));
        Assert.Null(ProviderQuotaUsageCalculator.GetRemainingPercent(10m, 0m));
    }

    [Fact]
    public void Used_percent_remains_available_for_text_display()
    {
        Assert.Equal(62.4m, ProviderQuotaUsageCalculator.GetUsedPercent(62.35m, 100m));
        Assert.Equal(37.6m, ProviderQuotaUsageCalculator.GetUsedPercent(37.65m, 100m));
    }
}
