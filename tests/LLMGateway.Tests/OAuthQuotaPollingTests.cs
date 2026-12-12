using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;

namespace LLMGateway.Tests;

public sealed class OAuthQuotaPollingTests
{
    private static readonly SidebarQuotaProvider Provider = new("p", "a", "Name", AccountScopeKey: "scope");
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static SidebarQuotaSnapshot Usage(decimal? used, DateTimeOffset? timestamp = null)
        => SidebarQuotaSnapshot.FromCodex(new(timestamp ?? Start, null, null,
            new(used, 300, null), null, new(true, false, "0")));

    [Fact]
    public void Cubic_cadence_is_monotone_and_ignores_credits_and_expired_windows()
    {
        Assert.Equal(300, OAuthQuotaPolling.Interval(Usage(null), Start).TotalSeconds);
        Assert.Equal(266.25, OAuthQuotaPolling.Interval(Usage(50), Start).TotalSeconds);
        Assert.Equal(30, OAuthQuotaPolling.Interval(Usage(100), Start).TotalSeconds);
        for (int i = 1; i <= 100; i++)
        {
            var interval = OAuthQuotaPolling.Interval(Usage(i), Start);
            Assert.True(interval < OAuthQuotaPolling.Interval(Usage(i - 1), Start));
            if (i <= 96) Assert.True(interval.TotalSeconds > 60);
        }
        var both = SidebarQuotaSnapshot.FromCodex(new(Start, null, null,
            new(100, 300, Start), new(50, 10080, Start.AddDays(1)), null));
        Assert.Equal(266.25, OAuthQuotaPolling.Interval(both, Start).TotalSeconds);
        Assert.Equal(300, OAuthQuotaPolling.Interval(both, Start.AddDays(1)).TotalSeconds);
    }

    [Fact]
    public void Only_verified_enabled_antigravity_buckets_with_exact_usage_contribute()
    {
        var snapshot = new AntigravityQuotaSnapshot(Start, AntigravityQuotaSource.OAuth,
            AntigravityQuotaIdentityStatus.Verified, null, null, null,
            [new("g", "g", null, [new("a", "a", .5m, null, null, false, "5h"),
                new("b", "b", 0, null, null, true, "5h"), new("c", "c", null, null, null, false, "week", 0),
                new("d", "d", 0, Start, null, false, "5h")])]);
        double Seconds(AntigravityQuotaSnapshot value)
            => OAuthQuotaPolling.Interval(SidebarQuotaSnapshot.FromAntigravity(value), Start).TotalSeconds;
        Assert.Equal(266.25, Seconds(snapshot));
        Assert.Equal(300, Seconds(snapshot with { IdentityStatus = AntigravityQuotaIdentityStatus.Unverified }));
        Assert.Equal(300, Seconds(snapshot with { Source = AntigravityQuotaSource.OfficialCli }));
    }

    [Fact]
    public async Task Manual_and_automatic_waiters_share_one_flight_and_only_last_cancel_stops_it()
    {
        int reads = 0;
        var response = new TaskCompletionSource<SidebarQuotaSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken upstream = default;
        var polls = new OAuthQuotaCoordinator((provider, token) =>
        {
            reads++;
            upstream = token;
            return response.Task;
        }, () => Start);
        using var first = new CancellationTokenSource();
        using var last = new CancellationTokenSource();
        var one = polls.ReadAsync(Provider, false, first.Token);
        var two = polls.ReadAsync(Provider with { Name = "new" }, true, last.Token);
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
        Assert.False(upstream.IsCancellationRequested);
        last.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => two);
        Assert.True(upstream.IsCancellationRequested);
        Assert.Equal(1, reads);
        response.SetResult(Usage(100));
        await polls.ReadAsync(Provider, false, default);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Different_scopes_are_independent_and_older_manual_results_cannot_overwrite()
    {
        var now = Start;
        int count = 0;
        var polls = new OAuthQuotaCoordinator((p, _) =>
        {
            count++;
            return Task.FromResult(Usage(p == Provider ? 100 : 0, now));
        }, () => now);
        var other = Provider with { AccountScopeKey = "changed" };
        await polls.ReadAsync(Provider, false, default);
        await polls.ReadAsync(other, false, default);
        now = now.AddSeconds(30);
        var fresh = await polls.ReadAsync(Provider, false, default);
        await polls.ReadAsync(other, false, default);
        Assert.Equal(3, count);
        Assert.Equal(270, polls.Delay(other).TotalSeconds);
        now = Start.AddSeconds(29);
        Assert.False(fresh.IsCached);
        var retained = await polls.ReadAsync(Provider, true, default);
        Assert.True(retained.IsCached);
        Assert.Same(fresh.Codex, retained.Codex);
        Assert.Equal(4, count);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            polls.ReadAsync(Provider with { AccountScopeKey = null }, false, default));
        Assert.Equal(4, count);
    }

    [Fact]
    public async Task Newer_history_raises_freshness_floor_without_postponing_due_live_read()
    {
        var now = Start;
        int calls = 0;
        var polls = new OAuthQuotaCoordinator((_, _) =>
        {
            calls++;
            return Task.FromResult(Usage(100, Start));
        }, () => now);
        var original = await polls.ReadAsync(Provider, false, default);
        Assert.Same(original, polls.Observe(Provider, Usage(0, Start)));
        var newer = Usage(50, Start.AddSeconds(15));
        Assert.Same(newer, polls.Observe(Provider, newer));
        Assert.Equal(30, polls.Delay(Provider).TotalSeconds);
        now += polls.Delay(Provider);
        var retained = await polls.ReadAsync(Provider, false, default);
        Assert.True(retained.IsCached);
        Assert.Same(newer.Codex, retained.Codex);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Failure_backoff_respects_retry_after_even_on_manual_refresh_and_recovers()
    {
        var now = Start;
        int count = 0;
        var polls = new OAuthQuotaCoordinator((p, _) => ++count switch
        {
            1 => Task.FromResult(Usage(100)),
            2 => throw new HttpRequestException(),
            3 => throw new OAuthQuotaRateLimitException(now.AddMinutes(7)),
            _ => Task.FromResult(Usage(50, now))
        }, () => now);
        await polls.ReadAsync(Provider, false, default);
        now += polls.Delay(Provider);
        await Assert.ThrowsAsync<HttpRequestException>(() => polls.ReadAsync(Provider, false, default));
        Assert.Equal(60, polls.Delay(Provider).TotalSeconds);
        now += polls.Delay(Provider);
        await Assert.ThrowsAsync<OAuthQuotaRateLimitException>(() => polls.ReadAsync(Provider, false, default));
        Assert.Equal(420, polls.Delay(Provider).TotalSeconds);
        await Assert.ThrowsAsync<OAuthQuotaRateLimitException>(() => polls.ReadAsync(Provider, true, default));
        Assert.Equal(3, count);
        now += polls.Delay(Provider);
        await polls.ReadAsync(Provider, false, default);
        Assert.Equal(266.25, polls.Delay(Provider).TotalSeconds);
    }
}
