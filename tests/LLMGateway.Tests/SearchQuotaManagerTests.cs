using LLMGateway.Core.Search;
using LLMGateway.Server.Search;

namespace LLMGateway.Tests;

public sealed class SearchQuotaManagerTests
{
    [Fact]
    public void RecordSuccess_IncrementsCounts_AndResetsFailures()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);

        manager.RecordSuccess("p1", today);
        var usage = manager.RecordSuccess("p1", today);

        Assert.Equal(2, usage.UsedToday);
        Assert.Equal(2, usage.UsedThisMonth);
        Assert.Equal(2, usage.TotalUsed);
        Assert.Equal(0, usage.ConsecutiveFailures);
    }

    [Fact]
    public void RecordFailure_TriggersCircuitBreaker_AfterThreshold()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);

        manager.RecordFailure("p1", today, now, maxConsecutiveFailures: 3);
        manager.RecordFailure("p1", today, now, maxConsecutiveFailures: 3);
        var usage = manager.RecordFailure("p1", today, now, maxConsecutiveFailures: 3, coolDown: TimeSpan.FromSeconds(60));

        Assert.Equal(3, usage.ConsecutiveFailures);
        Assert.NotNull(usage.CircuitBreakerUntilUtc);
        Assert.True(usage.IsCircuitBroken(now.AddSeconds(30)));
        Assert.False(usage.IsCircuitBroken(now.AddSeconds(70)));
    }

    [Fact]
    public void NewDay_ResetsUsedToday()
    {
        var manager = new SearchQuotaManager();
        var day1 = new DateOnly(2026, 8, 30);
        var day2 = new DateOnly(2026, 8, 31);

        manager.RecordSuccess("p1", day1);
        var usageDay2 = manager.GetUsage("p1", day2);

        Assert.Equal(0, usageDay2.UsedToday);
        Assert.Equal(1, usageDay2.UsedThisMonth);
        Assert.Equal(1, usageDay2.TotalUsed);
    }

    [Fact]
    public void RequestsPerMinute_UsesSlidingWindowAndAllowsAfterExpiry()
    {
        var manager = new SearchQuotaManager();
        var config = new SearchQuotaConfig(RequestsPerMinute: 1);
        var start = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);

        Assert.True(manager.TryAcquireRequest("p1", config, start));
        Assert.False(manager.TryAcquireRequest("p1", config, start.AddSeconds(30)));
        Assert.True(manager.TryAcquireRequest("p1", config, start.AddMinutes(1).AddSeconds(1)));
    }

    [Fact]
    public void RequestsPerMinute_IsIndependentPerProvider()
    {
        var manager = new SearchQuotaManager();
        var config = new SearchQuotaConfig(RequestsPerMinute: 1);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);

        Assert.True(manager.TryAcquireRequest("p1", config, now));
        Assert.True(manager.TryAcquireRequest("p2", config, now));
    }

    [Fact]
    public async Task GetAllUsages_DoesNotOverwriteConcurrentSuccesses()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        const int iterations = 50_000;
        using var start = new ManualResetEventSlim(false);

        var writer = Task.Factory.StartNew(
            () =>
            {
                start.Wait();
                for (var index = 0; index < iterations; index++)
                {
                    manager.RecordSuccess("p1", today);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        var reader = Task.Factory.StartNew(
            () =>
            {
                start.Wait();
                for (var index = 0; index < iterations; index++)
                {
                    manager.GetAllUsages(today);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        start.Set();
        await Task.WhenAll(writer, reader);

        Assert.Equal(iterations, manager.GetUsage("p1", today).UsedToday);
    }
}
