using System.Net;
using System.Collections.Concurrent;
using System.Reflection;
using LLMGateway.Core.Search;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.Search;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class SearchExecutionServiceUsageTests
{
    [Fact]
    public async Task Successful_search_records_provider_result_count_and_channel()
    {
        var store = new CapturingSearchUsageStore();
        var service = CreateService(store, HttpStatusCode.OK,
            """{"results":[{"title":"Result","url":"https://example.test/","content":"snippet"}]}""");

        var response = await service.ExecuteSearchAsync(
            new SearchQuery("sensitive user query"),
            channel: SearchRequestChannel.Mcp);

        Assert.Single(response.Results);
        var record = Assert.Single(store.Records);
        Assert.Equal(SearchRequestChannel.Mcp, record.Channel);
        Assert.Equal("search-p1", record.ProviderId);
        Assert.Equal("测试搜索源", record.ProviderName);
        Assert.Equal(SearchRequestStatus.Succeeded, record.Status);
        Assert.Equal(1, record.ResultCount);
        // SearchRequestRecord 故意没有 Query 字段：查询词不会落入使用统计账本。
    }

    [Fact]
    public async Task Failed_search_is_recorded_without_provider_or_query()
    {
        var store = new CapturingSearchUsageStore();
        var service = CreateService(store, HttpStatusCode.BadGateway, "upstream failed");

        await Assert.ThrowsAsync<HttpRequestException>(() => service.ExecuteSearchAsync(new SearchQuery("private query")));

        var record = Assert.Single(store.Records);
        Assert.Equal(SearchRequestChannel.Http, record.Channel);
        Assert.Equal(SearchRequestStatus.Failed, record.Status);
        Assert.Equal(string.Empty, record.ProviderId);
        Assert.Equal("失败/未知", record.ProviderName);
        Assert.Equal(0, record.ResultCount);
    }

    [Fact]
    public async Task Race_returns_winner_before_loser_and_persists_each_started_call_once()
    {
        var providers = new[]
        {
            CreateRaceProvider("race-slow", "https://slow.search.example.test/search", priority: 1),
            CreateRaceProvider("race-fast", "https://fast.search.example.test/search", priority: 2)
        };
        var slowStarted = NewSignal();
        var slowCancelled = NewSignal();
        var releaseSlow = NewSignal();
        var persistence = new CapturingQuotaPersistence();
        try
        {
            var handler = new StubHandler(async (request, cancellationToken) =>
            {
                if (request.RequestUri!.Host.StartsWith("slow.", StringComparison.Ordinal))
                {
                    slowStarted.TrySetResult(true);
                    using var registration = cancellationToken.Register(() => slowCancelled.TrySetResult(true));
                    await releaseSlow.Task.ConfigureAwait(false); // Model a provider that completes despite cancellation.
                }
                else
                {
                    await slowStarted.Task.ConfigureAwait(false);
                }

                return SearchResponseMessage();
            });
            var (service, quotaManager) = CreateRaceService(handler, providers, persistence.Repository);

            var execution = service.ExecuteSearchAsync(new SearchQuery("race settlement"));
            await Task.WhenAll(slowStarted.Task, slowCancelled.Task, persistence.FirstWriteStarted.Task).WaitAsync(TimeSpan.FromSeconds(10));
            var response = await execution.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("race-fast", response.UpstreamProviderId);
            Assert.Empty(persistence.Writes);
            releaseSlow.TrySetResult(true);
            persistence.ReleaseWrites();
            await service.DisposeAsync(); // shutdown drains both reservations
            foreach (var provider in providers)
            {
                var usage = quotaManager.GetUsage(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow));
                Assert.Equal(1, usage.UsedToday);
                Assert.Equal(1, usage.UsedThisMonth);
                Assert.Equal(1, usage.TotalUsed);
                Assert.Equal(0, usage.ConsecutiveFailures);
            }

            var persisted = persistence.Writes.ToArray();
            Assert.Equal(2, persisted.Length);
            Assert.All(persisted, quota => Assert.Equal(1, quota.TotalUsed));
            Assert.Equal(1, persisted[^1].TotalUsed);
        }
        finally
        {
            releaseSlow.TrySetResult(true);
            persistence.ReleaseWrites();
        }
    }

    [Fact]
    public async Task Race_returns_result_while_usage_store_is_blocked_and_drains_once()
    {
        var writeStarted = NewSignal();
        var releaseWrite = NewSignal();
        var usage = new CapturingSearchUsageStore(async token =>
        {
            writeStarted.TrySetResult(true);
            await releaseWrite.Task.WaitAsync(token);
        });
        using var handler = new StubHandler((_, _) => Task.FromResult(SearchResponseMessage()));
        var service = new SearchExecutionService(new SearchQuotaManager(), new StubHttpClientFactory(handler),
            NullLogger<SearchExecutionService>.Instance, usage);
        service.UpdateConfiguration([CreateRaceProvider("race", "https://search.example.test/search", 1)],
            new Dictionary<string, string?>(), SearchRoutingStrategy.RaceSpeed);
        try
        {
            var search = service.ExecuteSearchAsync(new SearchQuery("fixture"), channel: SearchRequestChannel.Mcp);
            await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var result = await search.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("race", result.UpstreamProviderId);
            Assert.Empty(usage.Records);
            var drain = service.DisposeAsync().AsTask();
            Assert.False(drain.IsCompleted);
            releaseWrite.TrySetResult(true);
            await drain.WaitAsync(TimeSpan.FromSeconds(3));
            var recorded = Assert.Single(usage.Records);
            Assert.Equal(SearchRequestStatus.Succeeded, recorded.Status);
            Assert.Equal(SearchRequestChannel.Mcp, recorded.Channel);
        }
        finally
        {
            releaseWrite.TrySetResult(true);
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Race_winner_cancels_loser_and_persists_its_quota_without_failure()
    {
        var providers = new[]
        {
            CreateRaceProvider("race-cancelled-loser", "https://slow.search.example.test/search", priority: 1),
            CreateRaceProvider("race-cancelling-winner", "https://fast.search.example.test/search", priority: 2)
        };
        var slowStarted = NewSignal();
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.Host.StartsWith("slow.", StringComparison.Ordinal))
            {
                slowStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await slowStarted.Task.ConfigureAwait(false);
            }

            return SearchResponseMessage();
        });
        var persistence = new CapturingQuotaPersistence();
        persistence.ReleaseWrites();
        var (service, quotaManager) = CreateRaceService(handler, providers, persistence.Repository);

        var response = await service.ExecuteSearchAsync(new SearchQuery("race cancellation settlement"))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("race-cancelling-winner", response.UpstreamProviderId);
        await service.DisposeAsync();
        foreach (var provider in providers)
        {
            var usage = quotaManager.GetUsage(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow));
            Assert.Equal(1, usage.TotalUsed);
            Assert.Equal(0, usage.ConsecutiveFailures);
        }

        var loser = Assert.Single(persistence.Writes, static quota => quota.ProviderId == "race-cancelled-loser");
        Assert.Equal(1, loser.UsedToday);
        Assert.Equal(1, loser.UsedThisMonth);
        Assert.Equal(1, loser.TotalUsed);
        Assert.Equal(0, loser.ConsecutiveFailures);
    }

    [Fact]
    public async Task Race_cancelled_in_flight_calls_consume_quota_without_counting_as_provider_failures()
    {
        var started = new[] { NewSignal(), NewSignal() };
        var providers = new[]
        {
            CreateRaceProvider("race-p1", "https://p1.search.example.test/search", priority: 1),
            CreateRaceProvider("race-p2", "https://p2.search.example.test/search", priority: 2)
        };
        var persistence = new CapturingQuotaPersistence();
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            var index = request.RequestUri!.Host.StartsWith("p1.", StringComparison.Ordinal) ? 0 : 1;
            started[index].TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return SearchResponseMessage();
        });
        var (service, quotaManager) = CreateRaceService(handler, providers, persistence.Repository);
        using var cancellation = new CancellationTokenSource();

        var execution = service.ExecuteSearchAsync(new SearchQuery("cancel race"), cancellation.Token);
        await Task.WhenAll(started.Select(static signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        persistence.ReleaseWrites();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        await service.DisposeAsync();
        foreach (var provider in providers)
        {
            var usage = quotaManager.GetUsage(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow));
            Assert.Equal(1, usage.TotalUsed);
            Assert.Equal(0, usage.ConsecutiveFailures);
        }
        Assert.Equal(2, persistence.Writes.Count);
        Assert.All(persistence.Writes, quota => Assert.Equal(1, quota.TotalUsed));
    }

    [Theory]
    [InlineData(SearchRoutingStrategy.PriorityFailover)]
    [InlineData(SearchRoutingStrategy.RaceSpeed)]
    public async Task Upstream_timeout_is_distinguished_from_caller_cancellation(SearchRoutingStrategy strategy)
    {
        var provider = CreateRaceProvider("timeout", "https://timeout.search.example.test/search", 1);
        using var handler = new StubHandler((_, _) => throw new TaskCanceledException("simulated transport timeout"));
        var (service, _) = CreateRaceService(handler, [provider]);
        service.UpdateConfiguration([provider], new Dictionary<string, string?>(), strategy);

        await Assert.ThrowsAsync<TimeoutException>(() => service.ExecuteSearchAsync(new SearchQuery("synthetic")));
    }

    [Fact]
    public async Task Race_failed_upstream_calls_consume_quota_and_increment_failures()
    {
        var providers = new[]
        {
            CreateRaceProvider("race-p1", "https://p1.search.example.test/search", priority: 1),
            CreateRaceProvider("race-p2", "https://p2.search.example.test/search", priority: 2)
        };
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("upstream failed")
        }));
        var (service, quotaManager) = CreateRaceService(handler, providers);

        await Assert.ThrowsAsync<HttpRequestException>(() => service.ExecuteSearchAsync(new SearchQuery("failed race")));

        foreach (var provider in providers)
        {
            var usage = quotaManager.GetUsage(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow));
            Assert.Equal(1, usage.UsedToday);
            Assert.Equal(1, usage.UsedThisMonth);
            Assert.Equal(1, usage.TotalUsed);
            Assert.Equal(1, usage.ConsecutiveFailures);
        }
    }

    [Fact]
    public async Task Race_rate_limit_rejection_does_not_consume_upstream_quota()
    {
        var provider = CreateRaceProvider(
            "race-limited",
            "https://limited.search.example.test/search",
            priority: 1,
            quota: new SearchQuotaConfig(RequestsPerMinute: 1));
        var quotaManager = new SearchQuotaManager();
        var now = DateTimeOffset.UtcNow;
        Assert.True(quotaManager.TryReserveAttempt(
            provider.Id,
            provider.Quota,
            DateOnly.FromDateTime(now.UtcDateTime),
            now,
            out var inFlightRequest,
            out _));
        Assert.True(inFlightRequest!.MarkStarted(now, out _));
        var sendCount = 0;
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref sendCount);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"results\":[]}")
            };
        });
        var service = CreateRaceService(handler, [provider], quotaManager).Service;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExecuteSearchAsync(new SearchQuery("rate limited")));

        Assert.Equal("search_rate_limited", exception.Message);
        Assert.Equal(0, quotaManager.GetUsage(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow)).TotalUsed);
        Assert.Equal(0, sendCount);
        Assert.True(inFlightRequest.CompleteCancellation());
        inFlightRequest.Dispose();
        Assert.Equal(1, quotaManager.GetUsage(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow)).TotalUsed);
    }

    [Fact]
    public async Task ConcurrentRequestsReserveHardQuotaAtomicallyAndOnlyOneReachesUpstream()
    {
        var provider = CreateRaceProvider(
            "race-single-quota",
            "https://quota.search.example.test/search",
            priority: 1,
            quota: new SearchQuotaConfig(DailyLimit: 1, MonthlyLimit: 1, TotalLimit: 1));
        var started = NewSignal();
        var release = NewSignal();
        var sendCount = 0;
        var handler = new StubHandler(async (_, _) =>
        {
            Interlocked.Increment(ref sendCount);
            started.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            return SearchResponseMessage();
        });
        var quotaManager = new SearchQuotaManager();
        var (service, _) = CreateRaceService(handler, [provider], quotaManager);

        static async Task<bool> WasSuccessfulOrQuotaBlocked(Task<SearchResponse> execution)
        {
            try
            {
                await execution.ConfigureAwait(false);
                return true;
            }
            catch (InvalidOperationException exception) when (exception.Message == "no_search_providers_available")
            {
                return false;
            }
        }

        var outcomes = Enumerable.Range(0, 32)
            .Select(_ => WasSuccessfulOrQuotaBlocked(service.ExecuteSearchAsync(new SearchQuery("concurrent hard quota"))))
            .ToArray();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, Volatile.Read(ref sendCount));
        }
        finally
        {
            release.TrySetResult(true);
        }

        var succeeded = await Task.WhenAll(outcomes);
        Assert.Single(succeeded, static result => result);
        Assert.Equal(1, Volatile.Read(ref sendCount));
        var usage = quotaManager.GetUsage(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow));
        Assert.Equal(1, usage.UsedToday);
        Assert.Equal(1, usage.UsedThisMonth);
        Assert.Equal(1, usage.TotalUsed);
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("monthly")]
    [InlineData("total")]
    public async Task AlreadyExhaustedHardQuotaNeverSendsUpstreamRequest(string quotaType)
    {
        var quota = quotaType switch
        {
            "daily" => new SearchQuotaConfig(DailyLimit: 1),
            "monthly" => new SearchQuotaConfig(MonthlyLimit: 1),
            _ => new SearchQuotaConfig(TotalLimit: 1)
        };
        var provider = CreateRaceProvider("race-exhausted", "https://exhausted.search.example.test/search", 1, quota);
        var quotaManager = new SearchQuotaManager();
        quotaManager.RecordSuccess(provider.Id, DateOnly.FromDateTime(DateTime.UtcNow));
        var sendCount = 0;
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref sendCount);
            return SearchResponseMessage();
        });
        var (service, _) = CreateRaceService(handler, [provider], quotaManager);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExecuteSearchAsync(new SearchQuery("already exhausted")));

        Assert.Equal("no_search_providers_available", exception.Message);
        Assert.Equal(0, sendCount);
    }

    [Fact]
    public async Task Search_started_after_utc_midnight_uses_new_day_for_usage_and_persistence()
    {
        var provider = CreateRaceProvider(
            "search-midnight",
            "https://midnight.search.example.test/search",
            priority: 1,
            quota: new SearchQuotaConfig(DailyLimit: 1, MonthlyLimit: 1, TotalLimit: 1));
        var admittedAt = new DateTimeOffset(2026, 8, 30, 23, 59, 59, TimeSpan.Zero);
        var dispatchAt = new DateTimeOffset(2026, 8, 31, 0, 0, 1, TimeSpan.Zero);
        var dispatchDate = DateOnly.FromDateTime(dispatchAt.UtcDateTime);
        var timeProvider = new MutableTimeProvider(admittedAt);
        var quotaManager = new SearchQuotaManager();
        var validator = new DispatchValidator(() => timeProvider.SetUtcNow(dispatchAt));
        var persistence = new CapturingQuotaPersistence();
        persistence.ReleaseWrites();
        var sendCount = 0;
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref sendCount);
            return SearchResponseMessage();
        });
        var service = CreateTimedService(quotaManager, provider, handler, timeProvider, validator, persistence.Repository);

        var response = await service.ExecuteSearchAsync(new SearchQuery("midnight quota"));

        Assert.Single(response.Results);
        Assert.Equal(1, sendCount);
        var usage = quotaManager.GetUsage(provider.Id, dispatchDate);
        Assert.Equal(dispatchDate, usage.LastResetDate);
        Assert.Equal(1, usage.UsedToday);
        Assert.Equal(1, usage.UsedThisMonth);
        Assert.Equal(1, usage.TotalUsed);

        var persisted = Assert.Single(persistence.Writes);
        Assert.Equal(dispatchDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), persisted.LastResetDate);
        Assert.Equal(1, persisted.UsedToday);
        Assert.Equal(1, persisted.UsedThisMonth);
        Assert.Equal(1, persisted.TotalUsed);
    }

    [Fact]
    public async Task Search_started_after_month_end_uses_new_month_for_usage()
    {
        var provider = CreateRaceProvider(
            "search-month-end",
            "https://month-end.search.example.test/search",
            priority: 1,
            quota: new SearchQuotaConfig(DailyLimit: 1, MonthlyLimit: 1, TotalLimit: 1));
        var admittedAt = new DateTimeOffset(2026, 1, 31, 23, 59, 59, TimeSpan.Zero);
        var dispatchAt = new DateTimeOffset(2026, 2, 1, 0, 0, 1, TimeSpan.Zero);
        var dispatchDate = DateOnly.FromDateTime(dispatchAt.UtcDateTime);
        var timeProvider = new MutableTimeProvider(admittedAt);
        var quotaManager = new SearchQuotaManager();
        var validator = new DispatchValidator(() => timeProvider.SetUtcNow(dispatchAt));
        var sendCount = 0;
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref sendCount);
            return SearchResponseMessage();
        });
        var service = CreateTimedService(quotaManager, provider, handler, timeProvider, validator);

        var response = await service.ExecuteSearchAsync(new SearchQuery("month-end quota"));

        Assert.Single(response.Results);
        Assert.Equal(1, sendCount);
        var usage = quotaManager.GetUsage(provider.Id, dispatchDate);
        Assert.Equal(dispatchDate, usage.LastResetDate);
        Assert.Equal(1, usage.UsedToday);
        Assert.Equal(1, usage.UsedThisMonth);
        Assert.Equal(1, usage.TotalUsed);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("cancel")]
    public async Task Failed_or_cancelled_started_search_uses_actual_dispatch_date(string outcome)
    {
        var provider = CreateRaceProvider("search-midnight-" + outcome, "https://midnight-outcome.search.example.test/search", 1);
        var admittedAt = new DateTimeOffset(2026, 8, 30, 23, 59, 59, TimeSpan.Zero);
        var dispatchAt = new DateTimeOffset(2026, 8, 31, 0, 0, 1, TimeSpan.Zero);
        var dispatchDate = DateOnly.FromDateTime(dispatchAt.UtcDateTime);
        var timeProvider = new MutableTimeProvider(admittedAt);
        var quotaManager = new SearchQuotaManager();
        var validator = new DispatchValidator(() => timeProvider.SetUtcNow(dispatchAt));
        var persistence = new CapturingQuotaPersistence();
        persistence.ReleaseWrites();
        using var cancellation = new CancellationTokenSource();
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            if (outcome == "cancel")
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("upstream failed") };
        });
        var service = CreateTimedService(quotaManager, provider, handler, timeProvider, validator, persistence.Repository);

        var execution = service.ExecuteSearchAsync(new SearchQuery("started failure or cancellation"), cancellation.Token);
        if (outcome == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => execution);
        }

        var usage = quotaManager.GetUsage(provider.Id, dispatchDate);
        Assert.Equal(dispatchDate, usage.LastResetDate);
        Assert.Equal(1, usage.UsedToday);
        Assert.Equal(1, usage.UsedThisMonth);
        Assert.Equal(1, usage.TotalUsed);
        Assert.Equal(outcome == "failure" ? 1 : 0, usage.ConsecutiveFailures);

        var persisted = Assert.Single(persistence.Writes);
        Assert.Equal(dispatchDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), persisted.LastResetDate);
        Assert.Equal(1, persisted.UsedToday);
        Assert.Equal(1, persisted.UsedThisMonth);
        Assert.Equal(1, persisted.TotalUsed);
        Assert.Equal(outcome == "failure" ? 1 : 0, persisted.ConsecutiveFailures);
    }

    [Fact]
    public async Task Search_is_rejected_when_new_cycle_quota_fills_before_dispatch_and_releases_rpm()
    {
        var provider = CreateRaceProvider(
            "search-full-new-cycle",
            "https://full-cycle.search.example.test/search",
            priority: 1,
            quota: new SearchQuotaConfig(DailyLimit: 1, MonthlyLimit: 1, TotalLimit: 5, RequestsPerMinute: 1));
        var admittedAt = new DateTimeOffset(2026, 9, 30, 23, 59, 59, TimeSpan.Zero);
        var dispatchAt = new DateTimeOffset(2026, 10, 1, 0, 0, 1, TimeSpan.Zero);
        var dispatchDate = DateOnly.FromDateTime(dispatchAt.UtcDateTime);
        var timeProvider = new MutableTimeProvider(admittedAt);
        var quotaManager = new SearchQuotaManager();
        var validator = new DispatchValidator(() =>
        {
            timeProvider.SetUtcNow(dispatchAt);
            quotaManager.RecordSuccess(provider.Id, dispatchDate);
        });
        var sendCount = 0;
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref sendCount);
            return SearchResponseMessage();
        });
        var service = CreateTimedService(quotaManager, provider, handler, timeProvider, validator);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExecuteSearchAsync(new SearchQuery("new cycle is full")));

        Assert.Equal("no_search_providers_available", exception.Message);
        Assert.Equal(0, sendCount);
        var usage = quotaManager.GetUsage(provider.Id, dispatchDate);
        Assert.Equal(dispatchDate, usage.LastResetDate);
        Assert.Equal(1, usage.UsedToday);
        Assert.Equal(1, usage.UsedThisMonth);
        Assert.Equal(1, usage.TotalUsed);

        Assert.True(quotaManager.TryReserveAttempt(
            provider.Id,
            new SearchQuotaConfig(RequestsPerMinute: 1),
            dispatchDate,
            dispatchAt,
            out var afterRelease,
            out var rpmFailure), rpmFailure.ToString());
        afterRelease!.Dispose();
    }

    [Fact]
    public async Task Late_search_settlement_does_not_roll_usage_back_to_dispatch_date()
    {
        var provider = CreateRaceProvider("search-late-settlement", "https://late.search.example.test/search", 1);
        var dispatchAt = new DateTimeOffset(2026, 1, 31, 23, 59, 59, TimeSpan.Zero);
        var nextDayAt = new DateTimeOffset(2026, 2, 1, 0, 0, 1, TimeSpan.Zero);
        var dispatchDate = DateOnly.FromDateTime(dispatchAt.UtcDateTime);
        var nextDate = DateOnly.FromDateTime(nextDayAt.UtcDateTime);
        var timeProvider = new MutableTimeProvider(dispatchAt);
        var quotaManager = new SearchQuotaManager();
        var upstreamStarted = NewSignal();
        var releaseUpstream = NewSignal();
        var persistence = new CapturingQuotaPersistence();
        persistence.ReleaseWrites();
        var handler = new StubHandler(async (_, _) =>
        {
            upstreamStarted.TrySetResult(true);
            await releaseUpstream.Task.ConfigureAwait(false);
            return SearchResponseMessage();
        });
        var service = CreateTimedService(quotaManager, provider, handler, timeProvider, configurationRepository: persistence.Repository);

        try
        {
            var execution = service.ExecuteSearchAsync(new SearchQuery("late settlement"));
            await upstreamStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            timeProvider.SetUtcNow(nextDayAt);
            quotaManager.GetUsage(provider.Id, nextDate);
            releaseUpstream.TrySetResult(true);
            var response = await execution.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Single(response.Results);
            var usage = quotaManager.GetUsage(provider.Id, nextDate);
            Assert.Equal(nextDate, usage.LastResetDate);
            Assert.Equal(0, usage.UsedToday);
            Assert.Equal(0, usage.UsedThisMonth);
            Assert.Equal(1, usage.TotalUsed);

            var persisted = Assert.Single(persistence.Writes);
            Assert.Equal(nextDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), persisted.LastResetDate);
            Assert.Equal(0, persisted.UsedToday);
            Assert.Equal(0, persisted.UsedThisMonth);
            Assert.Equal(1, persisted.TotalUsed);
        }
        finally
        {
            releaseUpstream.TrySetResult(true);
        }
    }

    [Fact]
    public async Task OpenCircuitNeverSendsUpstreamRequest()
    {
        var provider = CreateRaceProvider("race-open-circuit", "https://open.search.example.test/search", 1);
        var quotaManager = new SearchQuotaManager();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 3; index++)
        {
            quotaManager.RecordFailure(provider.Id, today, now);
        }

        var sendCount = 0;
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref sendCount);
            return SearchResponseMessage();
        });
        var (service, _) = CreateRaceService(handler, [provider], quotaManager);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExecuteSearchAsync(new SearchQuery("open circuit")));

        Assert.Equal("no_search_providers_available", exception.Message);
        Assert.Equal(0, sendCount);
    }

    private static SearchExecutionService CreateService(
        CapturingSearchUsageStore store,
        HttpStatusCode statusCode,
        string responseBody)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(responseBody)
        });
        var service = new SearchExecutionService(
            new SearchQuotaManager(),
            new StubHttpClientFactory(handler),
            NullLogger<SearchExecutionService>.Instance,
            store);
        service.UpdateConfiguration(
        [
            new SearchProviderConfig(
                "search-p1",
                "测试搜索源",
                SearchProviderKind.SearXNG,
                "https://search.example.test/search",
                Enabled: true)
        ],
        new Dictionary<string, string?>(),
        SearchRoutingStrategy.PriorityFailover);
        return service;
    }

    private static (SearchExecutionService Service, SearchQuotaManager QuotaManager) CreateRaceService(
        StubHandler handler,
        IReadOnlyList<SearchProviderConfig> providers,
        IStoredGatewayConfigurationRepository? configurationRepository = null)
        => CreateRaceService(handler, providers, new SearchQuotaManager(), configurationRepository);

    private static (SearchExecutionService Service, SearchQuotaManager QuotaManager) CreateRaceService(
        StubHandler handler,
        IReadOnlyList<SearchProviderConfig> providers,
        SearchQuotaManager quotaManager,
        IStoredGatewayConfigurationRepository? configurationRepository = null)
    {
        var service = new SearchExecutionService(
            quotaManager,
            new StubHttpClientFactory(handler),
            NullLogger<SearchExecutionService>.Instance,
            configurationRepository: configurationRepository);
        service.UpdateConfiguration(providers, new Dictionary<string, string?>(), SearchRoutingStrategy.RaceSpeed);
        return (service, quotaManager);
    }

    private static SearchExecutionService CreateTimedService(
        SearchQuotaManager quotaManager,
        SearchProviderConfig provider,
        StubHandler handler,
        TimeProvider timeProvider,
        ISearchProviderCredentialDispatchValidator? credentialDispatchValidator = null,
        IStoredGatewayConfigurationRepository? configurationRepository = null)
    {
        var service = new SearchExecutionService(
            quotaManager,
            new StubHttpClientFactory(handler),
            NullLogger<SearchExecutionService>.Instance,
            configurationRepository: configurationRepository,
            credentialDispatchValidator: credentialDispatchValidator,
            timeProvider: timeProvider);
        service.UpdateConfiguration([provider], new Dictionary<string, string?>(), SearchRoutingStrategy.PriorityFailover);
        return service;
    }

    private static SearchProviderConfig CreateRaceProvider(
        string id,
        string endpoint,
        int priority,
        SearchQuotaConfig? quota = null)
        => new(id, id, SearchProviderKind.SearXNG, endpoint, Priority: priority, Enabled: true, Quota: quota);

    private static TaskCompletionSource<bool> NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private readonly object _sync = new();
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync) return _now;
        }

        public void SetUtcNow(DateTimeOffset now)
        {
            lock (_sync) _now = now;
        }
    }

    private sealed class DispatchValidator(Action onValidate) : ISearchProviderCredentialDispatchValidator
    {
        public ValueTask<string?> ValidateSearchProviderAsync(
            string providerId,
            string kind,
            string? apiKey,
            string endpointUrl,
            CancellationToken cancellationToken = default)
        {
            onValidate();
            return ValueTask.FromResult<string?>(null);
        }
    }

    private static HttpResponseMessage SearchResponseMessage()
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"results\":[{\"title\":\"Result\",\"url\":\"https://result.example.test/\",\"content\":\"snippet\"}]}")
        };

    private sealed class CapturingSearchUsageStore(Func<CancellationToken, Task>? beforeRecord = null) : ISearchUsageStore
    {
        public List<SearchRequestRecord> Records { get; } = [];

        public async Task RecordAsync(SearchRequestRecord record, CancellationToken cancellationToken = default)
        {
            if (beforeRecord is not null)
                await beforeRecord(cancellationToken);
            Records.Add(record);
        }

        public Task<IReadOnlyList<SearchRequestRecord>> GetRecordsAsync(DateTimeOffset? from = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SearchRequestRecord>>(Records);

        public Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSnapshotAsync(
            SearchRequestGroupBy groupBy,
            DateTimeOffset? from = null,
            CancellationToken cancellationToken = default)
        {
            var filtered = SearchUsageAggregator.Filter(Records, from);
            return Task.FromResult((SearchUsageAggregator.Summarize(filtered), SearchUsageAggregator.Group(filtered, groupBy)));
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            : this((request, _) => Task.FromResult(handler(request)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class CapturingQuotaPersistence
    {
        private readonly TaskCompletionSource<bool> _allowWrites = NewSignal();
        private int _writeCount;

        public TaskCompletionSource<bool> FirstWriteStarted { get; } = NewSignal();
        public ConcurrentQueue<StoredSearchQuota> Writes { get; } = new();
        public IStoredGatewayConfigurationRepository Repository { get; }

        public CapturingQuotaPersistence()
        {
            var proxy = DispatchProxy.Create<IStoredGatewayConfigurationRepository, QuotaPersistenceProxy>();
            ((QuotaPersistenceProxy)(object)proxy).Owner = this;
            Repository = proxy;
        }

        public void ReleaseWrites() => _allowWrites.TrySetResult(true);

        private async Task PersistAsync(StoredSearchQuota quota)
        {
            if (Interlocked.Increment(ref _writeCount) == 1)
            {
                FirstWriteStarted.TrySetResult(true);
                await _allowWrites.Task.ConfigureAwait(false);
            }

            Writes.Enqueue(quota);
        }

        public class QuotaPersistenceProxy : DispatchProxy
        {
            public CapturingQuotaPersistence Owner { get; set; } = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                ArgumentNullException.ThrowIfNull(targetMethod);
                if (targetMethod.Name == nameof(IStoredGatewayConfigurationRepository.UpdateSearchQuotaAsync) &&
                    args is { Length: > 0 } && args[0] is StoredSearchQuota quota)
                {
                    return Owner.PersistAsync(quota);
                }

                throw new NotSupportedException($"Unexpected repository call: {targetMethod.Name}.");
            }
        }
    }
}
