using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

public sealed record CodexLiveQuotaPreflightResult(
    CodexOAuthUsageSnapshot? Snapshot,
    bool IsLiveSnapshot,
    bool WasCached,
    bool UsedRecentFallback,
    string? FailureCode)
{
    internal string? SourceCredentialFingerprint { get; init; }
}

/// <summary>Bounded, account-scoped cache and singleflight for Codex usage reads.</summary>
public sealed class CodexLiveQuotaPreflightCache
{
    public static readonly TimeSpan DefaultFreshLifetime = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DefaultNearLimitLifetime = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultFallbackMaximumAge = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultFailureBackoff = TimeSpan.FromSeconds(5);

    private readonly object _entriesLock = new();
    private readonly Dictionary<CacheKey, CacheEntry> _entries = [];
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _freshLifetime;
    private readonly TimeSpan _nearLimitLifetime;
    private readonly TimeSpan _fallbackMaximumAge;
    private readonly TimeSpan _fallbackReadTimeout;
    private readonly TimeSpan _failureBackoff;
    private readonly TimeSpan _refreshTimeout;
    private readonly int _maximumEntries;

    public CodexLiveQuotaPreflightCache(
        TimeProvider? timeProvider = null,
        TimeSpan? freshLifetime = null,
        TimeSpan? nearLimitLifetime = null,
        TimeSpan? fallbackMaximumAge = null,
        TimeSpan? fallbackReadTimeout = null,
        TimeSpan? failureBackoff = null,
        TimeSpan? refreshTimeout = null,
        int maximumEntries = 256)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _freshLifetime = RequirePositive(freshLifetime ?? DefaultFreshLifetime, nameof(freshLifetime));
        _nearLimitLifetime = RequirePositive(nearLimitLifetime ?? DefaultNearLimitLifetime, nameof(nearLimitLifetime));
        _fallbackMaximumAge = RequirePositive(fallbackMaximumAge ?? DefaultFallbackMaximumAge, nameof(fallbackMaximumAge));
        _fallbackReadTimeout = RequirePositive(fallbackReadTimeout ?? TimeSpan.FromSeconds(3), nameof(fallbackReadTimeout));
        _failureBackoff = RequirePositive(failureBackoff ?? DefaultFailureBackoff, nameof(failureBackoff));
        _refreshTimeout = RequirePositive(refreshTimeout ?? TimeSpan.FromSeconds(30), nameof(refreshTimeout));
        _maximumEntries = maximumEntries > 0 ? maximumEntries : throw new ArgumentOutOfRangeException(nameof(maximumEntries));
    }

    public async Task<CodexLiveQuotaPreflightResult> GetOrRefreshAsync(
        string providerId,
        string accountScopeKey,
        string accessToken,
        CodexQuotaProtectionSettings settings,
        bool forceRefresh,
        Func<CancellationToken, Task<CodexOAuthUsageSnapshot>> readLiveAsync,
        Func<CodexOAuthUsageSnapshot?, CancellationToken, Task<CodexOAuthUsageSnapshot?>> readFallbackAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountScopeKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentNullException.ThrowIfNull(readLiveAsync);
        ArgumentNullException.ThrowIfNull(readFallbackAsync);

        var key = new CacheKey(providerId, accountScopeKey);
        var tokenFingerprint = GetCredentialFingerprint(accessToken);
        var entry = GetEntryAndPin(key);
        try
        {
            Task<CodexLiveQuotaPreflightResult> resultTask;
            TaskCompletionSource<CodexLiveQuotaPreflightResult>? refreshSource = null;
            var joinedInFlightRequest = false;
            var now = _timeProvider.GetUtcNow();

            lock (entry.SyncRoot)
            {
                if (entry.InFlightTask is not null &&
                    (!forceRefresh ||
                     (entry.InFlightIsForced && string.Equals(entry.InFlightTokenFingerprint, tokenFingerprint, StringComparison.Ordinal))))
                {
                    resultTask = entry.InFlightTask;
                    joinedInFlightRequest = true;
                }
                else if (!forceRefresh &&
                         entry.LastSnapshot is { } cached &&
                         entry.FreshUntilUtc > now &&
                         IsUsable(cached, settings, now))
                {
                    return new(cached, IsLiveSnapshot: false, WasCached: true, UsedRecentFallback: false, FailureCode: null);
                }
                else if (!forceRefresh &&
                         string.Equals(entry.FailureTokenFingerprint, tokenFingerprint, StringComparison.Ordinal) &&
                         entry.FailureRetryAfterUtc > now &&
                         entry.FailureResult is { } failed)
                {
                    return WithCacheState(failed, settings, now);
                }
                else
                {
                    refreshSource = new TaskCompletionSource<CodexLiveQuotaPreflightResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    resultTask = refreshSource.Task;
                    entry.InFlightTask = resultTask;
                    entry.InFlightTokenFingerprint = tokenFingerprint;
                    entry.InFlightIsForced = forceRefresh;
                    Volatile.Write(ref entry.IsInFlight, 1);
                }
            }

            if (refreshSource is not null)
            {
                _ = RefreshAsync(
                    entry,
                    tokenFingerprint,
                    settings,
                    readLiveAsync,
                    readFallbackAsync,
                    refreshSource);
            }

            var result = await resultTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return joinedInFlightRequest ? result with { WasCached = true } : result;
        }
        finally
        {
            ReleaseEntry(entry);
        }
    }

    private async Task RefreshAsync(
        CacheEntry entry,
        string tokenFingerprint,
        CodexQuotaProtectionSettings settings,
        Func<CancellationToken, Task<CodexOAuthUsageSnapshot>> readLiveAsync,
        Func<CodexOAuthUsageSnapshot?, CancellationToken, Task<CodexOAuthUsageSnapshot?>> readFallbackAsync,
        TaskCompletionSource<CodexLiveQuotaPreflightResult> refreshSource)
    {
        CodexLiveQuotaPreflightResult result;
        try
        {
            using var timeout = new CancellationTokenSource(_refreshTimeout);
            var snapshot = await readLiveAsync(timeout.Token).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            if (!IsUsable(snapshot, settings, now))
            {
                result = new(snapshot, IsLiveSnapshot: true, WasCached: false, UsedRecentFallback: false,
                    FailureCode: "quota_window_unavailable")
                {
                    SourceCredentialFingerprint = tokenFingerprint
                };
                SetFailure(entry, tokenFingerprint, result, now, refreshSource.Task);
            }
            else
            {
                var decision = CodexQuotaProtectionRules.Evaluate(snapshot, settings, now);
                var lowestRemaining = new[] { snapshot.Primary?.RemainingPercent, snapshot.Secondary?.RemainingPercent }
                    .Where(static remaining => remaining is not null)
                    .Select(static remaining => remaining!.Value)
                    .DefaultIfEmpty(100m)
                    .Min();
                var lifetime = decision.Blocked || lowestRemaining <= 5m ? _nearLimitLifetime : _freshLifetime;
                lock (entry.SyncRoot)
                {
                    if (ReferenceEquals(entry.InFlightTask, refreshSource.Task))
                    {
                        entry.LastSnapshot = snapshot;
                        entry.FreshUntilUtc = now + lifetime;
                        entry.FailureResult = null;
                        entry.FailureTokenFingerprint = null;
                        entry.FailureRetryAfterUtc = DateTimeOffset.MinValue;
                    }
                }
                result = new(snapshot, IsLiveSnapshot: true, WasCached: false, UsedRecentFallback: false,
                    FailureCode: null)
                {
                    SourceCredentialFingerprint = tokenFingerprint
                };
            }
        }
        catch (Exception exception)
        {
            try
            {
                result = await ResolveFailureAsync(
                    entry,
                    tokenFingerprint,
                    settings,
                    exception,
                    readFallbackAsync,
                    refreshSource.Task).ConfigureAwait(false);
            }
            catch
            {
                result = new(null, IsLiveSnapshot: false, WasCached: false, UsedRecentFallback: false,
                    FailureCode: "quota_usage_check_failed")
                {
                    SourceCredentialFingerprint = tokenFingerprint
                };
            }
        }

        refreshSource.TrySetResult(result);
        lock (entry.SyncRoot)
        {
            if (ReferenceEquals(entry.InFlightTask, refreshSource.Task))
            {
                entry.InFlightTask = null;
                entry.InFlightTokenFingerprint = null;
                entry.InFlightIsForced = false;
                Volatile.Write(ref entry.IsInFlight, 0);
            }
        }
        TrimEntries();
    }

    private async Task<CodexLiveQuotaPreflightResult> ResolveFailureAsync(
        CacheEntry entry,
        string tokenFingerprint,
        CodexQuotaProtectionSettings settings,
        Exception exception,
        Func<CodexOAuthUsageSnapshot?, CancellationToken, Task<CodexOAuthUsageSnapshot?>> readFallbackAsync,
        Task<CodexLiveQuotaPreflightResult> refreshTask)
    {
        var now = _timeProvider.GetUtcNow();
        var failureCode = GetFailureCode(exception);
        CodexOAuthUsageSnapshot? previous;
        lock (entry.SyncRoot)
        {
            previous = entry.LastSnapshot;
        }

        CodexOAuthUsageSnapshot? fallback = null;
        if (IsRecoverableTransient(exception))
        {
            if (IsRecentUsable(previous, settings, now))
            {
                fallback = previous;
            }
            else
            {
                try
                {
                    using var fallbackTimeout = new CancellationTokenSource(_fallbackReadTimeout);
                    var persisted = await readFallbackAsync(previous, fallbackTimeout.Token).ConfigureAwait(false);
                    if (IsRecentUsable(persisted, settings, now)) fallback = persisted;
                }
                catch
                {
                    // A local history read is best effort; the live failure remains fail closed.
                }
            }
        }

        var result = new CodexLiveQuotaPreflightResult(
            fallback,
            IsLiveSnapshot: false,
            WasCached: false,
            UsedRecentFallback: fallback is not null,
            FailureCode: failureCode)
        {
            SourceCredentialFingerprint = tokenFingerprint
        };
        lock (entry.SyncRoot)
        {
            if (ReferenceEquals(entry.InFlightTask, refreshTask) &&
                fallback is not null &&
                (entry.LastSnapshot is null || fallback.FetchedAtUtc > entry.LastSnapshot.FetchedAtUtc))
            {
                entry.LastSnapshot = fallback;
                entry.FreshUntilUtc = DateTimeOffset.MinValue;
            }
        }
        SetFailure(entry, tokenFingerprint, result, now, refreshTask);
        return result;
    }

    private void SetFailure(
        CacheEntry entry,
        string tokenFingerprint,
        CodexLiveQuotaPreflightResult result,
        DateTimeOffset now,
        Task<CodexLiveQuotaPreflightResult> refreshTask)
    {
        lock (entry.SyncRoot)
        {
            if (!ReferenceEquals(entry.InFlightTask, refreshTask)) return;
            entry.FailureResult = result;
            entry.FailureTokenFingerprint = tokenFingerprint;
            entry.FailureRetryAfterUtc = now + _failureBackoff;
            if (result.Snapshot is null || !result.UsedRecentFallback)
            {
                entry.FreshUntilUtc = DateTimeOffset.MinValue;
            }
        }
    }

    private CodexLiveQuotaPreflightResult WithCacheState(
        CodexLiveQuotaPreflightResult result,
        CodexQuotaProtectionSettings settings,
        DateTimeOffset now)
    {
        var snapshot = result.Snapshot;
        if (result.UsedRecentFallback && !IsRecentUsable(snapshot, settings, now)) snapshot = null;
        return result with
        {
            Snapshot = snapshot,
            IsLiveSnapshot = false,
            WasCached = true,
            UsedRecentFallback = result.UsedRecentFallback && snapshot is not null
        };
    }

    private bool IsRecentUsable(CodexOAuthUsageSnapshot? snapshot, CodexQuotaProtectionSettings settings, DateTimeOffset now)
        => snapshot is not null &&
           snapshot.FetchedAtUtc <= now &&
           now - snapshot.FetchedAtUtc <= _fallbackMaximumAge &&
           IsUsable(snapshot, settings, now);

    private static bool IsUsable(CodexOAuthUsageSnapshot snapshot, CodexQuotaProtectionSettings settings, DateTimeOffset now)
        => CodexQuotaProtectionRules.HasUsableWindow(snapshot, settings, now);

    private static bool IsRecoverableTransient(Exception exception)
        => exception is HttpRequestException or HttpIOException or IOException or TimeoutException or OperationCanceledException ||
           exception is OAuthTokenException { Code: "codex_usage_http_429" } ||
           exception is OAuthTokenException { Code: var code } &&
           code.StartsWith("codex_usage_http_5", StringComparison.Ordinal);

    internal static string GetFailureCode(Exception exception)
    {
        if (exception is OAuthTokenException { Code: "codex_usage_http_401" }) return "codex_usage_http_401";
        if (exception is OAuthTokenException { Code: "codex_usage_http_429" }) return "codex_usage_http_429";
        if (exception is OAuthTokenException { Code: var code } && code.StartsWith("codex_usage_http_5", StringComparison.Ordinal))
        {
            var suffix = code["codex_usage_http_".Length..];
            return suffix.Length is >= 3 and <= 3 && suffix.All(char.IsAsciiDigit)
                ? "codex_usage_http_" + suffix
                : "quota_usage_http_failure";
        }

        return exception switch
        {
            HttpRequestException or HttpIOException or IOException => "quota_usage_network_error",
            OperationCanceledException or TimeoutException => "quota_usage_timeout",
            OAuthTokenException { Code: "codex_usage_response_invalid" } => "quota_usage_response_invalid",
            OAuthTokenException => "quota_usage_provider_error",
            _ => "quota_usage_check_failed"
        };
    }

    private CacheEntry GetEntryAndPin(CacheKey key)
    {
        lock (_entriesLock)
        {
            var now = _timeProvider.GetUtcNow();
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.LastAccessUtc = now;
                Interlocked.Increment(ref existing.ReferenceCount);
                return existing;
            }

            if (_entries.Count >= _maximumEntries)
            {
                var oldest = _entries
                    .Where(static pair => Volatile.Read(ref pair.Value.IsInFlight) == 0 && Volatile.Read(ref pair.Value.ReferenceCount) == 0)
                    .OrderBy(static pair => pair.Value.LastAccessUtc)
                    .Select(static pair => (CacheKey?)pair.Key)
                    .FirstOrDefault();
                if (oldest is { } oldestKey) _entries.Remove(oldestKey);
            }

            if (_entries.Count >= _maximumEntries)
            {
                // Keep the retained cache bounded when every entry is in use.
                // This request can still perform a preflight without retaining a new key.
                var transient = new CacheEntry(now) { ReferenceCount = 1 };
                return transient;
            }

            var created = new CacheEntry(now);
            created.ReferenceCount = 1;
            _entries.Add(key, created);
            return created;
        }
    }

    private void ReleaseEntry(CacheEntry entry)
    {
        Interlocked.Decrement(ref entry.ReferenceCount);
        TrimEntries();
    }

    private void TrimEntries()
    {
        lock (_entriesLock)
        {
            while (_entries.Count > _maximumEntries)
            {
                var oldest = _entries
                    .Where(static pair => Volatile.Read(ref pair.Value.IsInFlight) == 0 && Volatile.Read(ref pair.Value.ReferenceCount) == 0)
                    .OrderBy(static pair => pair.Value.LastAccessUtc)
                    .Select(static pair => (CacheKey?)pair.Key)
                    .FirstOrDefault();
                if (oldest is not { } oldestKey) break;
                _entries.Remove(oldestKey);
            }
        }
    }

    internal static string GetCredentialFingerprint(string accessToken)
    {
        var tokenBytes = Encoding.UTF8.GetBytes(accessToken);
        try
        {
            return Convert.ToHexString(SHA256.HashData(tokenBytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
        }
    }

    private static TimeSpan RequirePositive(TimeSpan value, string parameterName)
        => value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(parameterName);

    private readonly record struct CacheKey(string ProviderId, string AccountScopeKey);

    private sealed class CacheEntry(DateTimeOffset lastAccessUtc)
    {
        public object SyncRoot { get; } = new();
        public DateTimeOffset LastAccessUtc { get; set; } = lastAccessUtc;
        public CodexOAuthUsageSnapshot? LastSnapshot { get; set; }
        public DateTimeOffset FreshUntilUtc { get; set; } = DateTimeOffset.MinValue;
        public CodexLiveQuotaPreflightResult? FailureResult { get; set; }
        public string? FailureTokenFingerprint { get; set; }
        public DateTimeOffset FailureRetryAfterUtc { get; set; } = DateTimeOffset.MinValue;
        public Task<CodexLiveQuotaPreflightResult>? InFlightTask { get; set; }
        public string? InFlightTokenFingerprint { get; set; }
        public bool InFlightIsForced { get; set; }
        public int IsInFlight;
        public int ReferenceCount;
    }
}
