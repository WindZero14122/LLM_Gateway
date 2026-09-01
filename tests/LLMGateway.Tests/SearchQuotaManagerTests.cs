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
}
