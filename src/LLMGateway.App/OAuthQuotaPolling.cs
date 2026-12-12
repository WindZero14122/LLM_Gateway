using LLMGateway.Core.Antigravity;

namespace LLMGateway.App;

// Display polling only. Inference protection has its own freshness policy.
internal static class OAuthQuotaPolling
{
    internal static TimeSpan Interval(SidebarQuotaSnapshot? snapshot, DateTimeOffset now)
    {
        decimal used = 0;
        void Include(decimal? percent, DateTimeOffset? reset)
        {
            if (percent is >= 0 and <= 100 && !(reset <= now))
                used = Math.Max(used, percent.Value / 100m);
        }

        if (snapshot?.Codex is { } codex)
        {
            Include(codex.Primary?.UsedPercent, codex.Primary?.ResetsAtUtc);
            Include(codex.Secondary?.UsedPercent, codex.Secondary?.ResetsAtUtc);
        }
        if (snapshot?.Antigravity is { Source: AntigravityQuotaSource.OAuth,
            IdentityStatus: AntigravityQuotaIdentityStatus.Verified } google)
        {
            foreach (var group in google.Groups)
            foreach (var bucket in group.Buckets)
                Include(bucket.GetExactUsedPercent(), bucket.ResetsAtUtc);
        }
        return TimeSpan.FromSeconds((double)(300m - 270m * used * used * used));
    }
}

internal sealed class OAuthQuotaRateLimitException(DateTimeOffset retryAt)
    : HttpRequestException("Quota refresh rate limited.")
{
    public DateTimeOffset RetryAt { get; } = retryAt;
}

// Demand-driven: neither an idle app nor a hidden view owns a polling loop.
internal sealed class OAuthQuotaCoordinator(
    Func<SidebarQuotaProvider, CancellationToken, Task<SidebarQuotaSnapshot>> fetch,
    Func<DateTimeOffset> now)
{
    private sealed class Entry
    {
        public DateTimeOffset Next;
        public SidebarQuotaSnapshot? Last;
        public int Failures;
        public DateTimeOffset RetryAfter;
        public Flight? Pending;
    }

    private sealed class Flight
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<SidebarQuotaSnapshot> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters;
    }

    private readonly Dictionary<SidebarQuotaProvider, Entry> _entries = [];
    private readonly object _gate = new();

    // A rename is not a new account. Do not coalesce accounts lacking a verified scope.
    private static SidebarQuotaProvider Identity(SidebarQuotaProvider provider) => provider with { Name = string.Empty };

    // History and explicit estimates can arrive between two polls. They raise the
    // freshness floor without moving the deadline or being treated as a live read.
    internal SidebarQuotaSnapshot Observe(SidebarQuotaProvider provider, SidebarQuotaSnapshot observation)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(Identity(provider), out var entry)) return observation;
            if (entry.Last is { } last && Timestamp(last) >= Timestamp(observation)) return last;
            entry.Last = observation;
            return observation;
        }
    }

    internal TimeSpan Delay(SidebarQuotaProvider provider)
    {
        lock (_gate)
            return _entries.TryGetValue(Identity(provider), out var entry)
                ? TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerSecond, (entry.Next - now()).Ticks))
                : TimeSpan.FromMinutes(5);
    }

    internal async Task<SidebarQuotaSnapshot> ReadAsync(SidebarQuotaProvider provider, bool manual, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(provider.AccountId) || string.IsNullOrWhiteSpace(provider.AccountScopeKey))
            throw new InvalidOperationException("oauth_account_identity_missing");

        var key = Identity(provider);
        Entry entry;
        Flight flight;
        bool start;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                if (_entries.Count >= 256)
                {
                    var oldest = _entries.Where(pair => pair.Value.Pending is null)
                        .OrderBy(pair => pair.Value.Next).FirstOrDefault();
                    if (oldest.Key is null) throw new InvalidOperationException("oauth_quota_busy");
                    _entries.Remove(oldest.Key);
                }
                _entries.Add(key, entry = new());
            }
            start = entry.Pending is null;
            if (start && entry.Next > now())
            {
                if (entry.Failures > 0 && (!manual || entry.RetryAfter > now()))
                    throw new OAuthQuotaRateLimitException(entry.Next);
                if (!manual && entry.Last is not null) return entry.Last with { IsCached = true };
            }
            flight = entry.Pending ??= new();
            flight.Waiters++;
        }

        if (start) _ = RunAsync(provider, entry, flight);
        try
        {
            return await flight.Result.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            bool cancel;
            lock (_gate)
            {
                cancel = --flight.Waiters == 0 && entry.Pending == flight;
                if (cancel) entry.Pending = null;
            }
            if (cancel)
            {
                try { flight.Stop.Cancel(); }
                catch (ObjectDisposedException) { } // Completed between detaching and cancellation.
            }
        }
    }

    private async Task RunAsync(SidebarQuotaProvider provider, Entry entry, Flight flight)
    {
        try
        {
            var snapshot = await fetch(provider, flight.Stop.Token).ConfigureAwait(false);
            var at = now();
            lock (_gate)
            {
                if (entry.Pending != flight) return;
                if (entry.Last is { } last && Timestamp(last) >= Timestamp(snapshot))
                    snapshot = last with { IsCached = true };
                entry.Next = at + OAuthQuotaPolling.Interval(snapshot, at);
                entry.Failures = 0;
                entry.RetryAfter = default;
                entry.Last = snapshot;
                entry.Pending = null;
                flight.Result.TrySetResult(snapshot);
            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (entry.Pending != flight) return;
                var at = now();
                entry.Failures = Math.Min(4, entry.Failures + 1);
                var seconds = Math.Min(300, 60 << (entry.Failures - 1));
                entry.Next = at + TimeSpan.FromSeconds(Math.Max(seconds, OAuthQuotaPolling.Interval(entry.Last, at).TotalSeconds));
                entry.RetryAfter = error is OAuthQuotaRateLimitException limited ? limited.RetryAt
                    : error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                        ? entry.Next : at.AddSeconds(30);
                if (entry.RetryAfter > entry.Next) entry.Next = entry.RetryAfter;
                entry.Pending = null;
                flight.Result.TrySetException(error);
            }
        }
        finally { flight.Stop.Dispose(); }
    }

    private static DateTimeOffset? Timestamp(SidebarQuotaSnapshot snapshot)
        => snapshot.Codex?.FetchedAtUtc ?? snapshot.Antigravity?.FetchedAtUtc;
}
