using LLMGateway.Core;
using LLMGateway.Core.Usage;

namespace LLMGateway.Tests;

public sealed class SidebarCostAggregatorTests
{
    [Fact]
    public void Aggregate_uses_half_open_twelve_hour_window_and_excludes_both_diagnostic_ids()
    {
        var now = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        var records = new[]
        {
            Record("from", now.AddHours(-12), "model"),
            Record("inside", now.AddHours(-11), "model"),
            Record("at-until", now, "model"),
            Record("test-request", now.AddHours(-1), "model"),
            Record("normal-request", now.AddHours(-1), "test-model")
        };

        var snapshot = SidebarCostAggregator.Aggregate(records, now);

        Assert.Equal(now.AddHours(-12), snapshot.From);
        Assert.Equal(now, snapshot.Until);
        Assert.Equal(2, snapshot.Summary.RequestCount);
        Assert.Equal(2, snapshot.Summary.AttemptCount);
    }

    [Fact]
    public void Aggregate_sums_known_tokens_and_cost_from_all_race_attempts()
    {
        var now = DateTimeOffset.UtcNow;
        var record = new UsageRecord("race", now.AddMinutes(-1), "model", false, 200, 1000,
        [
            Attempt("loser", isWinner: false, cost: 0.3m, input: 10),
            Attempt("winner", isWinner: true, cost: 0.7m, input: null)
        ]);

        var summary = SidebarCostAggregator.Aggregate([record], now).Summary;

        Assert.Equal(2, summary.AttemptCount);
        Assert.Equal(10, summary.InputTokens);
        Assert.Equal(1m, summary.EstimatedCost);
    }

    [Fact]
    public void Aggregate_counts_only_logically_succeeded_2xx_requests()
    {
        var now = DateTimeOffset.UtcNow;
        var records = new[]
        {
            Record("ok", now.AddMinutes(-3), "model", finalStatus: LogicalRequestStatus.Succeeded, statusCode: 200),
            Record("cancelled", now.AddMinutes(-2), "model", finalStatus: LogicalRequestStatus.Cancelled, statusCode: 200),
            Record("failed", now.AddMinutes(-1), "model", finalStatus: LogicalRequestStatus.Failed, statusCode: 200),
            Record("bad-status", now, "model", finalStatus: LogicalRequestStatus.Succeeded, statusCode: 500)
        };

        var summary = SidebarCostAggregator.Aggregate(records, now.AddMilliseconds(1)).Summary;

        Assert.Equal(4, summary.RequestCount);
        Assert.Equal(1, summary.SuccessfulRequestCount);
    }

    [Fact]
    public void Aggregate_preserves_null_when_all_token_or_cost_values_are_unknown()
    {
        var now = DateTimeOffset.UtcNow;
        var record = new UsageRecord("unknown", now.AddMinutes(-1), "model", false, 200, 100,
            [new UsageAttempt("p", "m", "u", 200, true, false, UsageTokens.Unknown, null, 100)]);

        var summary = SidebarCostAggregator.Aggregate([record], now).Summary;

        Assert.Null(summary.InputTokens);
        Assert.Null(summary.EstimatedCost);
    }

    [Fact]
    public void Aggregate_uses_existing_weighted_output_speed()
    {
        var now = DateTimeOffset.UtcNow;
        var records = new[]
        {
            Record("a", now.AddMinutes(-2), "model", Attempt(100, ttft: 100, duration: 1_100)),
            Record("b", now.AddMinutes(-1), "model", Attempt(900, ttft: 100, duration: 9_100))
        };

        var performance = SidebarCostAggregator.Aggregate(records, now).Performance;

        Assert.NotNull(performance);
        Assert.Equal(100d, performance.AverageOutputTokensPerSecond!.Value, 6);
        Assert.Equal(2, performance.OutputTokenSpeedSampleCount);
    }

    private static UsageRecord Record(
        string id,
        DateTimeOffset startedAt,
        string publicModel,
        LogicalRequestStatus finalStatus = LogicalRequestStatus.Succeeded,
        int statusCode = 200)
        => new(id, startedAt, publicModel, false, statusCode, 1_000,
            [Attempt(id, true, null, 1)], finalStatus);

    private static UsageRecord Record(string id, DateTimeOffset startedAt, string publicModel, UsageAttempt attempt)
        => new(id, startedAt, publicModel, false, 200, 1_000, [attempt]);

    private static UsageAttempt Attempt(string id, bool isWinner, decimal? cost, long? input)
        => new("provider", "model", id, 200, isWinner, false,
            new UsageTokens(input, null, null, 2, null, input is null ? null : input + 2), null, 500,
            cost, cost is null ? null : new UsagePriceSnapshot(null, null, null, null, "CNY"));

    private static UsageAttempt Attempt(long output, long ttft, long duration)
        => new("provider", "model", "upstream", 200, true, false,
            new UsageTokens(null, null, null, output, null, output), ttft, duration);
}
