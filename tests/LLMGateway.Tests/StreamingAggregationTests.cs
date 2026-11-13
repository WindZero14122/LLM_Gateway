using LLMGateway.Core;
using LLMGateway.Core.Search;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class StreamingAggregationTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_temporaryRoot))
            {
                Directory.Delete(_temporaryRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static UsageRecord CreateRecord(
        string id,
        DateTimeOffset startedAt,
        string publicModelId,
        int statusCode = 200,
        LogicalRequestStatus finalStatus = LogicalRequestStatus.Succeeded,
        params UsageAttempt[] attempts)
        => new(id, startedAt, publicModelId, false, statusCode, 500, attempts, finalStatus);

    private static UsageAttempt CreateAttempt(
        string providerId,
        string providerModelId,
        int statusCode = 200,
        bool isWinner = true,
        long inputTokens = 100,
        long cachedTokens = 20,
        long outputTokens = 50,
        decimal cost = 0.005m)
        => new(
            providerId,
            providerModelId,
            "upstream-model",
            statusCode,
            isWinner,
            false,
            new UsageTokens(inputTokens, cachedTokens, null, outputTokens, null, inputTokens + outputTokens),
            120,
            450,
            cost,
            new UsagePriceSnapshot(1.0m, 0.2m, null, 2.0m, "USD"),
            "test");

    [Fact]
    public void UsageSummaryAccumulator_matches_classic_Summarize()
    {
        var now = DateTimeOffset.UtcNow;
        var records = new List<UsageRecord>();
        for (var i = 0; i < 50; i++)
        {
            records.Add(CreateRecord(
                $"req-{i}",
                now.AddMinutes(-i),
                i % 2 == 0 ? "model-a" : "model-b",
                i % 5 == 0 ? 500 : 200,
                i % 5 == 0 ? LogicalRequestStatus.Failed : LogicalRequestStatus.Succeeded,
                CreateAttempt("p1", "pm1", cost: 0.01m * (i + 1)),
                CreateAttempt("p2", "pm2", isWinner: false, cost: 0.005m * (i + 1))));
        }

        var classic = UsageAggregator.Summarize(records);
        var accumulator = new UsageSummaryAccumulator();
        foreach (var r in records)
        {
            accumulator.Add(r);
        }
        var incremental = accumulator.Build();

        Assert.Equal(classic.RequestCount, incremental.RequestCount);
        Assert.Equal(classic.SuccessfulRequestCount, incremental.SuccessfulRequestCount);
        Assert.Equal(classic.AttemptCount, incremental.AttemptCount);
        Assert.Equal(classic.InputTokens, incremental.InputTokens);
        Assert.Equal(classic.CachedReadTokens, incremental.CachedReadTokens);
        Assert.Equal(classic.OutputTokens, incremental.OutputTokens);
        Assert.Equal(classic.EstimatedCost, incremental.EstimatedCost);
        Assert.Equal(classic.CacheHitRate, incremental.CacheHitRate);
        Assert.Equal(classic.CacheSavings, incremental.CacheSavings);
        Assert.Equal(classic.AverageTimeToFirstMeaningfulOutputMilliseconds, incremental.AverageTimeToFirstMeaningfulOutputMilliseconds);
        Assert.Equal(classic.AverageDurationMilliseconds, incremental.AverageDurationMilliseconds);
    }

    [Fact]
    public void UsageGroupAccumulator_matches_classic_Group()
    {
        var now = DateTimeOffset.UtcNow;
        var records = new List<UsageRecord>();
        for (var i = 0; i < 60; i++)
        {
            records.Add(CreateRecord(
                $"req-{i}",
                now.AddDays(-(i % 3)),
                i % 2 == 0 ? "model-a" : "model-b",
                attempts: [CreateAttempt(i % 3 == 0 ? "prov-1" : "prov-2", "pm-1")]));
        }

        foreach (var groupBy in new[] { UsageGroupBy.Day, UsageGroupBy.Provider, UsageGroupBy.ExposedModel })
        {
            var classic = UsageAggregator.Group(records, groupBy);
            var accumulator = new UsageGroupAccumulator(groupBy);
            foreach (var r in records)
            {
                accumulator.Add(r);
            }
            var incremental = accumulator.Build();

            Assert.Equal(classic.Count, incremental.Count);
            for (var g = 0; g < classic.Count; g++)
            {
                Assert.Equal(classic[g].Key, incremental[g].Key);
                Assert.Equal(classic[g].Summary.RequestCount, incremental[g].Summary.RequestCount);
                Assert.Equal(classic[g].Summary.EstimatedCost, incremental[g].Summary.EstimatedCost);
            }
        }
    }

    [Fact]
    public async Task SqliteUsageLedger_streaming_aggregations_match_memory_and_handle_empty_attempts()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repo = new SqliteGatewayConfigurationRepository(directories);
        await repo.InitializeAsync();
        var ledger = new SqliteUsageLedger(directories);

        var now = DateTimeOffset.UtcNow;
        // Include requests with multiple attempts, single attempt, and zero attempts
        await ledger.RecordAsync(CreateRecord("r-0", now.AddMinutes(-10), "m1", attempts: []));
        await ledger.RecordAsync(CreateRecord("r-1", now.AddMinutes(-5), "m1", attempts: [CreateAttempt("p2", "pm2", cost: 0.05m)]));
        await ledger.RecordAsync(CreateRecord("r-2", now.AddMinutes(-1), "m2", attempts: [
            CreateAttempt("p1", "pm1", isWinner: true, cost: 0.02m),
            CreateAttempt("p2", "pm2", isWinner: false, cost: 0.01m)
        ]));

        var summary = await ledger.GetSummaryAsync();
        Assert.Equal(3, summary.RequestCount);
        Assert.Equal(3, summary.SuccessfulRequestCount);
        Assert.Equal(3, summary.AttemptCount);

        var home = await ledger.GetHomeSnapshotAsync(now.AddHours(-1));
        Assert.Equal(3, home.Summary.RequestCount);
        Assert.Equal(3, home.Performance.Overall?.RequestCount);

        var (snapSummary, snapGroups) = await ledger.GetUsageSnapshotAsync(UsageGroupBy.Provider, now.AddHours(-1));
        Assert.Equal(3, snapSummary.RequestCount);
        Assert.Equal(2, snapGroups.Count); // p1, p2

        var sidebar = await ledger.GetSidebarCostSnapshotAsync(now);
        Assert.Equal(3, sidebar.Summary.RequestCount);
    }

    [Fact]
    public async Task SearchUsageStore_streaming_snapshot_matches_records()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repo = new SqliteGatewayConfigurationRepository(directories);
        await repo.InitializeAsync();
        var store = new SqliteSearchUsageStore(directories);

        var now = DateTimeOffset.UtcNow;
        await store.RecordAsync(new SearchRequestRecord(now.AddMinutes(-10), SearchRequestChannel.Http, "bing", "Bing", SearchRequestStatus.Succeeded, 250, 5));
        await store.RecordAsync(new SearchRequestRecord(now.AddMinutes(-5), SearchRequestChannel.Mcp, "google", "Google", SearchRequestStatus.EmptyResults, 180, 0));
        await store.RecordAsync(new SearchRequestRecord(now.AddMinutes(-1), SearchRequestChannel.Http, "bing", "Bing", SearchRequestStatus.Failed, 500, 0));

        var (summary, groups) = await store.GetSnapshotAsync(SearchRequestGroupBy.Provider, now.AddHours(-1));
        Assert.Equal(3, summary.RequestCount);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(1, summary.EmptyCount);
        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(5, summary.TotalResultCount);
        Assert.Equal(2, groups.Count);
    }
}
