using LLMGateway.Core;
using LLMGateway.Core.OAuth;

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
            new CodexOAuthUsageWindow(20m, 300, from.AddHours(1)),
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

    [Theory]
    [InlineData(5, false)]
    [InlineData(10, true)]
    [InlineData(49, true)]
    [InlineData(50, true)]
    public void Applies_the_low_delta_threshold_at_the_boundary(int hundredths, bool expectedEstimate)
    {
        var from = new DateTimeOffset(2026, 9, 22, 0, 0, 0, TimeSpan.Zero);
        var reset = from.AddHours(3);
        var delta = hundredths / 100m;

        var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
            new CodexOAuthUsageWindow(10m, 300, reset),
            from,
            new CodexOAuthUsageWindow(10m + delta, 300, reset),
            from.AddMinutes(1),
            12m,
            0,
            2);

        Assert.Equal(expectedEstimate, estimate is not null);
        if (delta == 0.1m && estimate is not null)
        {
            Assert.Equal("低", estimate.Confidence);
        }
    }

    [Fact]
    public void Conservative_api_equivalent_estimates_are_not_reported_as_lower_bounds()
    {
        var from = new DateTimeOffset(2026, 9, 22, 0, 0, 0, TimeSpan.Zero);
        var reset = from.AddHours(3);
        var metadata = new OAuthQuotaEstimateMetadata(
            QuotaEstimateQuality.Conservative,
            false,
            1m,
            12m,
            0,
            1,
            0,
            0,
            from,
            from.AddHours(1),
            ["partial_pricing_detected"]);

        var estimate = CodexOAuthQuotaEstimator.EstimateWindow(
            new CodexOAuthUsageWindow(10m, 300, reset),
            from,
            new CodexOAuthUsageWindow(11m, 300, reset),
            from.AddHours(1),
            12m,
            1,
            2,
            metadata: metadata);

        Assert.NotNull(estimate);
        Assert.False(estimate.IsLowerBound);
        Assert.Equal("低", estimate.Confidence);
        Assert.Equal(estimate.Confidence, estimate.Metadata?.Confidence);
        Assert.Equal(QuotaEstimateQuality.Conservative, estimate.Metadata?.Quality);
    }

    [Fact]
    public void Combine_interval_estimates_filters_external_usage_outliers_and_applies_floor()
    {
        var start = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        var reset = start.AddDays(5);
        QuotaIntervalObservation Obs(int hour, decimal delta, decimal cost) => new(
            start.AddHours(hour),
            start.AddHours(hour + 1),
            delta,
            cost,
            FullyPricedAttemptCount: 5,
            PartiallyPricedAttemptCount: 0,
            UnpricedAttemptCount: 0,
            UnattributedAttemptCount: 0,
            BoundaryExcludedAttemptCount: 0,
            MissingFinishedAtAttemptCount: 0,
            SampleCount: 3,
            IsHistorical: false,
            WindowMinutes: 10_080,
            ResetsAtUtc: reset,
            Warnings: []);

        // Implied limits: 300 (diluted outlier from external usage), 900, 1000, 1100.
        var combined = CodexOAuthQuotaEstimator.CombineIntervalEstimates(
            [Obs(0, 10m, 30m), Obs(1, 10m, 90m), Obs(2, 10m, 100m), Obs(3, 10m, 110m)]);
        Assert.NotNull(combined);
        Assert.Equal(1000m, combined.EstimatedCycleLimitCny);
        Assert.Equal(QuotaEstimateQuality.Complete, combined.Metadata?.Quality);
        Assert.Equal("高", combined.Confidence);
        Assert.Contains("outlier_intervals_filtered", combined.Metadata?.Warnings ?? []);

        // Floor lifts an estimate that is below actual current-cycle spend floor.
        var floored = CodexOAuthQuotaEstimator.CombineIntervalEstimates(
            [Obs(0, 10m, 30m)],
            currentCycleFloorCny: 620.5m);
        Assert.NotNull(floored);
        Assert.Equal(620.5m, floored.EstimatedCycleLimitCny);
        Assert.Contains("floor_adjusted_by_current_cycle_spend", floored.Metadata?.Warnings ?? []);
    }
}
