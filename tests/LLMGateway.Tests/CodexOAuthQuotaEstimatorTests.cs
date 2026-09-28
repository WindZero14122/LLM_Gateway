using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexOAuthQuotaEstimatorTests
{
    [Fact]
    public void Infers_cycle_limit_from_percent_delta_and_gateway_cost()
    {
        var from = new DateTimeOffset(2026, 9, 22, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(2);
        var reset = from.AddHours(3);
        var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
            new CodexOAuthUsageWindow(10m, 300, reset),
            from,
            new CodexOAuthUsageWindow(20m, 300, reset),
            to,
            12m,
            0,
            3);

        Assert.NotNull(estimate);
        Assert.Equal(120m, estimate.EstimatedCycleLimitCny);
        Assert.Equal(10m, estimate.ObservedPercentDelta);
        Assert.Equal(12m, estimate.GatewayCostCny);
        Assert.Equal("高", estimate.Confidence);
        Assert.False(estimate.IsLowerBound);
    }

    [Fact]
    public void Refuses_cross_reset_or_insufficient_observation()
    {
        var from = new DateTimeOffset(2026, 9, 22, 0, 0, 0, TimeSpan.Zero);
        var window = new CodexOAuthUsageWindow(90m, 300, from.AddHours(1));

        Assert.Null(CodexOAuthQuotaEstimator.EstimateWindow(
            window,
            from,
            new CodexOAuthUsageWindow(5m, 300, from.AddHours(6)),
            from.AddHours(2),
            20m,
            0,
            2));
        Assert.Null(CodexOAuthQuotaEstimator.EstimateWindow(
            new CodexOAuthUsageWindow(10m, 300, from.AddHours(1)),
            from,
            new CodexOAuthUsageWindow(10.2m, 300, from.AddHours(1)),
            from.AddHours(2),
            20m,
            0,
            2));
    }

    [Fact]
    public void Comparable_windows_use_one_interval_and_reject_weekly_limit_below_five_hour_limit()
    {
        var from = new DateTimeOffset(2026, 9, 22, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(2);
        var primaryReset = from.AddHours(3);
        var secondaryReset = from.AddDays(4);

        var valid = CodexOAuthQuotaEstimator.EstimateComparablePair(
            new CodexOAuthUsageWindow(10m, 300, primaryReset),
            new CodexOAuthUsageWindow(20m, 300, primaryReset),
            new CodexOAuthUsageWindow(5m, 10080, secondaryReset),
            new CodexOAuthUsageWindow(10m, 10080, secondaryReset),
            from,
            to,
            12m,
            0,
            3);

        Assert.NotNull(valid);
        Assert.Equal(120m, valid.Primary.EstimatedCycleLimitCny);
        Assert.Equal(240m, valid.Secondary.EstimatedCycleLimitCny);

        var contradictory = CodexOAuthQuotaEstimator.EstimateComparablePair(
            new CodexOAuthUsageWindow(10m, 300, primaryReset),
            new CodexOAuthUsageWindow(20m, 300, primaryReset),
            new CodexOAuthUsageWindow(5m, 10080, secondaryReset),
            new CodexOAuthUsageWindow(25m, 10080, secondaryReset),
            from,
            to,
            12m,
            0,
            3);

        Assert.Null(contradictory);
    }

    [Fact]
    public void Comparable_windows_reject_partially_priced_gateway_usage()
    {
        var from = new DateTimeOffset(2026, 9, 22, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddHours(2);
        var primaryReset = from.AddHours(3);
        var secondaryReset = from.AddDays(4);

        Assert.Null(CodexOAuthQuotaEstimator.EstimateComparablePair(
            new CodexOAuthUsageWindow(10m, 300, primaryReset),
            new CodexOAuthUsageWindow(20m, 300, primaryReset),
            new CodexOAuthUsageWindow(5m, 10080, secondaryReset),
            new CodexOAuthUsageWindow(10m, 10080, secondaryReset),
            from,
            to,
            12m,
            1,
            3));
    }
}
