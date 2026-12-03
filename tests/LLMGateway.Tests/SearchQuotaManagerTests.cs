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

    [Fact]
    public void LoadInitial_DoesNotReplaceLiveUsageWithAnOlderSnapshot()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        manager.LoadInitial([new SearchQuotaUsage("p1", 4, 9, 20, today)], today);
        manager.RecordSuccess("p1", today);

        manager.LoadInitial([new SearchQuotaUsage("p1", 4, 9, 20, today)], today);

        var usage = manager.GetUsage("p1", today);
        Assert.Equal(5, usage.UsedToday);
        Assert.Equal(10, usage.UsedThisMonth);
        Assert.Equal(21, usage.TotalUsed);
    }

    [Fact]
    public void OlderDateReadOrSettlement_DoesNotMoveResetDateBackwards()
    {
        var manager = new SearchQuotaManager();
        var day1 = new DateOnly(2026, 8, 30);
        var day2 = new DateOnly(2026, 8, 31);
        manager.RecordSuccess("p1", day1);
        manager.GetUsage("p1", day2);

        var afterOlderRead = manager.GetUsage("p1", day1);
        var afterOlderSettlement = manager.RecordSuccess("p1", day1);

        Assert.Equal(day2, afterOlderRead.LastResetDate);
        Assert.Equal(day2, afterOlderSettlement.LastResetDate);
        Assert.Equal(0, afterOlderSettlement.UsedToday);
        Assert.Equal(2, afterOlderSettlement.UsedThisMonth);
        Assert.Equal(2, afterOlderSettlement.TotalUsed);
    }

    [Fact]
    public void OlderMonthSettlement_DoesNotRestorePreviousMonthUsage()
    {
        var manager = new SearchQuotaManager();
        var january = new DateOnly(2026, 1, 31);
        var february = new DateOnly(2026, 2, 1);
        manager.RecordSuccess("p1", january);
        manager.GetUsage("p1", february);

        var usage = manager.RecordSuccess("p1", january);

        Assert.Equal(february, usage.LastResetDate);
        Assert.Equal(0, usage.UsedToday);
        Assert.Equal(0, usage.UsedThisMonth);
        Assert.Equal(2, usage.TotalUsed);
    }

    [Fact]
    public void LatePriorDayOutcomes_DoNotChangeCurrentCircuitState()
    {
        var manager = new SearchQuotaManager();
        var yesterday = new DateOnly(2026, 8, 30);
        var today = new DateOnly(2026, 8, 31);
        manager.RecordFailure("p1", yesterday, DateTimeOffset.UtcNow);
        manager.RecordSuccess("p1", today);

        var lateFailure = manager.RecordFailure("p1", yesterday, DateTimeOffset.UtcNow);
        var lateSuccess = manager.RecordSuccess("p1", yesterday);

        Assert.Equal(today, lateSuccess.LastResetDate);
        Assert.Equal(1, lateSuccess.UsedToday);
        Assert.Equal(4, lateSuccess.UsedThisMonth);
        Assert.Equal(4, lateSuccess.TotalUsed);
        Assert.Equal(0, lateSuccess.ConsecutiveFailures);
        Assert.Null(lateSuccess.CircuitBreakerUntilUtc);
        Assert.Equal(1, lateFailure.UsedToday);
        Assert.Equal(3, lateFailure.TotalUsed);
        Assert.Equal(0, lateFailure.ConsecutiveFailures);
    }

    [Fact]
    public void RecordFailure_ConsumesQuotaAndCancellationDoesNotAddFailure()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);

        var failed = manager.RecordFailure("p1", today, DateTimeOffset.UtcNow);
        var cancelled = manager.RecordCancellation("p1", today);

        Assert.Equal(2, cancelled.UsedToday);
        Assert.Equal(2, cancelled.UsedThisMonth);
        Assert.Equal(2, cancelled.TotalUsed);
        Assert.Equal(1, failed.ConsecutiveFailures);
        Assert.Equal(1, cancelled.ConsecutiveFailures);
    }
}
