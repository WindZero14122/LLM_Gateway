using System.Collections.Concurrent;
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

        using var first = Reserve(manager, "p1", config, start);
        Assert.True(first.MarkStarted(start, out _));
        Assert.True(first.CompleteCancellation());
        Assert.False(manager.TryReserveAttempt(
            "p1", config, DateOnly.FromDateTime(start.UtcDateTime), start.AddSeconds(30), out _, out var failure));
        Assert.Equal(SearchQuotaManager.AdmissionFailure.RequestsPerMinute, failure);
        using var expired = Reserve(manager, "p1", config, start.AddMinutes(1).AddSeconds(1));
    }

    [Fact]
    public void RequestsPerMinute_IsIndependentPerProvider()
    {
        var manager = new SearchQuotaManager();
        var config = new SearchQuotaConfig(RequestsPerMinute: 1);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);

        using var first = Reserve(manager, "p1", config, now);
        using var second = Reserve(manager, "p2", config, now);
    }

    [Fact]
    public void UnstartedRpmReservation_IsNotExpiredUntilReleased()
    {
        var manager = new SearchQuotaManager();
        var config = new SearchQuotaConfig(RequestsPerMinute: 1);
        var start = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        var pending = Reserve(manager, "p1", config, start);

        Assert.False(manager.TryReserveAttempt(
            "p1", config, DateOnly.FromDateTime(start.UtcDateTime), start.AddMinutes(2), out _, out var failure));
        Assert.Equal(SearchQuotaManager.AdmissionFailure.RequestsPerMinute, failure);

        pending.Dispose();
        using var afterRelease = Reserve(manager, "p1", config, start.AddMinutes(2));
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("monthly")]
    [InlineData("total")]
    public void HardQuota_IsCheckedBeforeAnotherReservation(string quotaType)
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        var config = quotaType switch
        {
            "daily" => new SearchQuotaConfig(DailyLimit: 1),
            "monthly" => new SearchQuotaConfig(MonthlyLimit: 1),
            _ => new SearchQuotaConfig(TotalLimit: 1)
        };
        manager.RecordSuccess("p1", today);

        var acquired = manager.TryReserveAttempt("p1", config, today, now, out var reservation, out var failure);

        Assert.False(acquired);
        Assert.Null(reservation);
        Assert.Equal(SearchQuotaManager.AdmissionFailure.QuotaExceeded, failure);
    }

    [Fact]
    public void ConcurrentReservations_NeverExceedDailyMonthlyOrTotalQuota()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        const int limit = 7;
        var config = new SearchQuotaConfig(DailyLimit: limit, MonthlyLimit: limit, TotalLimit: limit, RequestsPerMinute: 100);
        var acquired = new ConcurrentBag<SearchQuotaManager.Reservation>();

        Parallel.For(0, 100, index =>
        {
            if (manager.TryReserveAttempt("p1", config, today, now, out var reservation, out _))
            {
                acquired.Add(reservation!);
            }
        });

        Assert.Equal(limit, acquired.Count);
        Assert.All(acquired, reservation => Assert.True(reservation.MarkStarted(now, out _)));
        Parallel.ForEach(acquired, reservation =>
        {
            Assert.True(reservation.CompleteSuccess());
            reservation.Dispose();
        });

        var usage = manager.GetUsage("p1", today);
        Assert.Equal(limit, usage.UsedToday);
        Assert.Equal(limit, usage.UsedThisMonth);
        Assert.Equal(limit, usage.TotalUsed);
    }

    [Fact]
    public void PreStartRelease_ReturnsQuotaAndRpmReservation_ButStartedCancellationConsumesIt()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        var config = new SearchQuotaConfig(DailyLimit: 1, MonthlyLimit: 1, TotalLimit: 1, RequestsPerMinute: 1);
        var cancelledBeforeStart = Reserve(manager, "p1", config, now);
        cancelledBeforeStart.Dispose();

        var cancelledInFlight = Reserve(manager, "p1", config, now);
        Assert.True(cancelledInFlight.MarkStarted(now, out _));
        Assert.True(cancelledInFlight.CompleteCancellation());
        cancelledInFlight.Dispose();

        var usage = manager.GetUsage("p1", today);
        Assert.Equal(1, usage.UsedToday);
        Assert.Equal(1, usage.UsedThisMonth);
        Assert.Equal(1, usage.TotalUsed);
        Assert.Equal(0, usage.ConsecutiveFailures);
        Assert.False(manager.TryReserveAttempt("p1", config, today, now, out _, out var failure));
        Assert.Equal(SearchQuotaManager.AdmissionFailure.QuotaExceeded, failure);
    }

    [Fact]
    public void ExpiredCircuitBreaker_AllowsExactlyOneProbeAndSuccessClosesIt()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 3; i++)
        {
            manager.RecordFailure("p1", today, now);
        }

        var probeAt = now.AddSeconds(61);
        var probes = new ConcurrentBag<SearchQuotaManager.Reservation>();
        Parallel.For(0, 50, index =>
        {
            if (manager.TryReserveAttempt("p1", null, today, probeAt, out var reservation, out _))
            {
                probes.Add(reservation!);
            }
        });

        var probe = Assert.Single(probes);
        Assert.True(probe.MarkStarted(probeAt, out _));
        Assert.True(probe.CompleteSuccess());
        probe.Dispose();

        var usage = manager.GetUsage("p1", today);
        Assert.Equal(4, usage.TotalUsed);
        Assert.Equal(0, usage.ConsecutiveFailures);
        Assert.Null(usage.CircuitBreakerUntilUtc);
        using var nextRequest = Reserve(manager, "p1", null, probeAt.AddSeconds(1));
    }

    [Fact]
    public void SuccessFromOlderInFlightCall_DoesNotCloseANewerCircuitBreaker()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        var olderCall = Reserve(manager, "p1", null, now);
        Assert.True(olderCall.MarkStarted(now, out _));
        for (var index = 0; index < 3; index++)
        {
            manager.RecordFailure("p1", today, now);
        }

        Assert.True(olderCall.CompleteSuccess());
        olderCall.Dispose();

        var usage = manager.GetUsage("p1", today);
        Assert.Equal(3, usage.ConsecutiveFailures);
        Assert.Equal(now.AddSeconds(60), usage.CircuitBreakerUntilUtc);
        Assert.False(manager.TryReserveAttempt("p1", null, today, now.AddSeconds(30), out _, out var failure));
        Assert.Equal(SearchQuotaManager.AdmissionFailure.CircuitOpen, failure);
        using var probe = Reserve(manager, "p1", null, now.AddSeconds(61));
    }

    [Fact]
    public void ReservationMadeBeforeCircuitOpens_IsRejectedAtUpstreamDispatchBoundary()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        var staleReservation = Reserve(manager, "p1", null, now);
        for (var index = 0; index < 3; index++)
        {
            manager.RecordFailure("p1", today, now);
        }

        Assert.False(staleReservation.MarkStarted(now.AddSeconds(1), out var failure));
        Assert.Equal(SearchQuotaManager.AdmissionFailure.CircuitOpen, failure);
        staleReservation.Dispose();
        Assert.Equal(3, manager.GetUsage("p1", today).TotalUsed);
    }

    [Fact]
    public void CancelledHalfOpenProbe_ReleasesProbePermitWithoutResettingBreaker()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 3; i++)
        {
            manager.RecordFailure("p1", today, now);
        }

        var probeAt = now.AddSeconds(61);
        var firstProbe = Reserve(manager, "p1", null, probeAt);
        Assert.True(firstProbe.MarkStarted(probeAt, out _));
        Assert.True(firstProbe.CompleteCancellation());
        firstProbe.Dispose();

        using var secondProbe = Reserve(manager, "p1", null, probeAt.AddSeconds(1));
        Assert.True(secondProbe.MarkStarted(probeAt.AddSeconds(1), out _));
        Assert.True(secondProbe.CompleteSuccess());
    }

    [Fact]
    public void FailedHalfOpenProbe_RestartsCooldownBeforeAnotherProbe()
    {
        var manager = new SearchQuotaManager();
        var today = new DateOnly(2026, 8, 30);
        var now = new DateTimeOffset(2026, 8, 30, 10, 0, 0, TimeSpan.Zero);
        for (var index = 0; index < 3; index++)
        {
            manager.RecordFailure("p1", today, now);
        }

        var probeAt = now.AddSeconds(61);
        var failedProbe = Reserve(manager, "p1", null, probeAt);
        Assert.True(failedProbe.MarkStarted(probeAt, out _));
        Assert.True(failedProbe.CompleteFailure(probeAt));
        failedProbe.Dispose();

        var usage = manager.GetUsage("p1", today);
        Assert.Equal(4, usage.ConsecutiveFailures);
        Assert.Equal(probeAt.AddSeconds(60), usage.CircuitBreakerUntilUtc);
        Assert.False(manager.TryReserveAttempt("p1", null, today, probeAt.AddSeconds(30), out _, out var failure));
        Assert.Equal(SearchQuotaManager.AdmissionFailure.CircuitOpen, failure);
        using var laterProbe = Reserve(manager, "p1", null, probeAt.AddSeconds(61));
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

    private static SearchQuotaManager.Reservation Reserve(
        SearchQuotaManager manager,
        string providerId,
        SearchQuotaConfig? config,
        DateTimeOffset now)
    {
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        Assert.True(manager.TryReserveAttempt(providerId, config, date, now, out var reservation, out var failure), failure.ToString());
        return Assert.IsType<SearchQuotaManager.Reservation>(reservation);
    }
}
