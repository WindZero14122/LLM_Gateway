using LLMGateway.Core.Usage;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class UsageAnalyticsTests
{
    private static readonly TimeZoneInfo UtcPlusEight = TimeZoneInfo.CreateCustomTimeZone(
        "UsageAnalyticsUtcPlusEight",
        TimeSpan.FromHours(8),
        "UTC+08",
        "UTC+08");

    private static UsageRecord CreateRecord(
        string id,
        DateTimeOffset startedAt,
        params UsageAttempt[] attempts)
        => new(id, startedAt, "public-model", false, 200, 500, attempts, LogicalRequestStatus.Succeeded);

    private static UsageAttempt CreateAttempt(
        string provider = "provider",
        string model = "model",
        bool isWinner = true,
        UsageTokens? tokens = null)
        => new(provider, model, model, 200, isWinner, false, tokens ?? new UsageTokens(10, null, null, 2, null, 12), 100, 500);

    [Fact]
    public void Analytics_uses_local_buckets_and_an_exclusive_upper_bound()
    {
        var from = new DateTimeOffset(2025, 12, 31, 16, 0, 0, TimeSpan.Zero);
        var until = from.AddDays(1);
        var accumulator = new UsageAnalyticsAccumulator(from, until, UtcPlusEight);
        accumulator.Add(CreateRecord("before", from.AddTicks(-1), CreateAttempt()));
        accumulator.Add(CreateRecord("included", from.AddMinutes(20), CreateAttempt()));
        accumulator.Add(CreateRecord("at-until", until, CreateAttempt()));

        var snapshot = accumulator.Build();

        Assert.Equal(1, snapshot.Summary.RequestCount);
        Assert.Equal("2026-01-01", Assert.Single(snapshot.ByDay).Key);
        Assert.Equal("2026-01-01 00", Assert.Single(snapshot.ByHour).Key);
        Assert.Equal("provider", Assert.Single(snapshot.ByProvider).Key);
        Assert.Equal("model", Assert.Single(snapshot.ByProviderModel).Key);
    }

    [Theory]
    [InlineData(UsageTrendGranularity.Hour, true, true, false)]
    [InlineData(UsageTrendGranularity.Day, false, true, false)]
    [InlineData(UsageTrendGranularity.Month, false, true, true)]
    public void Analytics_only_builds_the_requested_trend_buckets(
        UsageTrendGranularity granularity,
        bool expectHour,
        bool expectDay,
        bool expectMonth)
    {
        var startedAt = new DateTimeOffset(2026, 5, 10, 12, 30, 0, TimeSpan.Zero);
        var accumulator = new UsageAnalyticsAccumulator(
            null,
            startedAt.AddHours(1),
            TimeZoneInfo.Utc,
            granularity);
        accumulator.Add(CreateRecord("included", startedAt, CreateAttempt()));

        var snapshot = accumulator.Build();

        Assert.Equal(expectHour, snapshot.ByHour.Count > 0);
        Assert.Equal(expectDay, snapshot.ByDay.Count > 0);
        Assert.Equal(expectMonth, snapshot.ByMonth.Count > 0);
        Assert.Single(snapshot.ByProvider);
        Assert.Single(snapshot.ByProviderModel);
    }

    [Fact]
    public void Analytics_default_granularity_preserves_all_existing_time_buckets()
    {
        var startedAt = new DateTimeOffset(2026, 5, 10, 12, 30, 0, TimeSpan.Zero);
        var accumulator = new UsageAnalyticsAccumulator(
            null,
            startedAt.AddHours(1),
            TimeZoneInfo.Utc);
        accumulator.Add(CreateRecord("included", startedAt, CreateAttempt()));

        var snapshot = accumulator.Build();

        Assert.Single(snapshot.ByHour);
        Assert.Single(snapshot.ByDay);
        Assert.Single(snapshot.ByMonth);
    }

    [Fact]
    public void Analytics_caps_all_time_months_at_twenty_four_and_keeps_unassigned_requests()
    {
        var until = new DateTimeOffset(2026, 5, 15, 0, 0, 0, TimeSpan.Zero);
        var accumulator = new UsageAnalyticsAccumulator(null, until, TimeZoneInfo.Utc);
        accumulator.Add(CreateRecord("old", new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        for (var month = new DateOnly(2024, 6, 1); month <= new DateOnly(2026, 5, 1); month = month.AddMonths(1))
        {
            var startedAt = new DateTimeOffset(month.Year, month.Month, 2, 0, 0, 0, TimeSpan.Zero);
            accumulator.Add(CreateRecord($"{month:yyyy-MM}", startedAt, CreateAttempt()));
        }

        accumulator.Add(CreateRecord("no-attempts", until.AddDays(-1)));
        var snapshot = accumulator.Build();

        Assert.Equal(24, snapshot.ByMonth.Count);
        Assert.Contains(snapshot.ByMonth, static group => group.Key.StartsWith("before:", StringComparison.Ordinal));
        Assert.Equal(2, Assert.Single(snapshot.ByProvider, static group => group.Key == "unassigned").Summary.RequestCount);
        Assert.Equal(2, Assert.Single(snapshot.ByProviderModel, static group => group.Key == "unassigned").Summary.RequestCount);
    }

    [Fact]
    public void Heatmap_preserves_zero_partial_and_unknown_token_states_on_local_dates()
    {
        var accumulator = new UsageHeatmapAccumulator(2026, UtcPlusEight);
        accumulator.Add(CreateRecord("complete", new DateTimeOffset(2025, 12, 31, 16, 0, 0, TimeSpan.Zero),
            CreateAttempt(tokens: new UsageTokens(0, null, null, 0, null, 0))));
        accumulator.Add(CreateRecord("partial", new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
            CreateAttempt(tokens: new UsageTokens(10, null, null, null, null, null))));
        accumulator.Add(CreateRecord("unknown", new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero)));

        var days = accumulator.Build();

        Assert.Equal(new DateOnly(2026, 1, 1), days[0].Date);
        Assert.Equal(UsageHeatmapDayStatus.Complete, days[0].Status);
        Assert.Equal(0, days[0].TotalTokens);
        Assert.Equal(UsageHeatmapDayStatus.Partial, days[1].Status);
        Assert.Equal(10, days[1].TotalTokens);
        Assert.Equal(UsageHeatmapDayStatus.Unknown, days[2].Status);
        Assert.Null(days[2].TotalTokens);
    }

    [Fact]
    public void Local_day_start_tracks_daylight_saving_transitions()
    {
        var pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        var springDay = UsageLocalTime.StartOfDateUtc(new DateOnly(2026, 3, 8), pacific);
        var nextDay = UsageLocalTime.StartOfDateUtc(new DateOnly(2026, 3, 9), pacific);

        Assert.Equal(TimeSpan.FromHours(23), nextDay - springDay);
    }
}
