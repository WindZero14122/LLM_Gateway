using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Server;

public enum GatewayAuthenticationStatus
{
    Authenticated,
    NotInitialized,
    MissingKey,
    InvalidKey
}

public sealed record GatewayAuthenticationResult(GatewayAuthenticationStatus Status)
{
    public bool IsAuthenticated => Status == GatewayAuthenticationStatus.Authenticated;
}

/// <summary>Stable caller partition for state that spans API requests.</summary>
public sealed record GatewayAuthenticationPartition(string Key)
{
    private const string LocalApiKeyPrefix = "local-api-key:";

    internal bool IsLocalApiKey =>
        Key.Length > LocalApiKeyPrefix.Length && Key.StartsWith(LocalApiKeyPrefix, StringComparison.Ordinal);

    public static GatewayAuthenticationPartition ForLocalApiKey(string keyId)
        => new(LocalApiKeyPrefix + keyId);

    public static GatewayAuthenticationPartition ForCodexClientToken(string accountId)
        => ForCodexClientToken(accountId, subjectId: null);

    public static GatewayAuthenticationPartition ForCodexClientToken(string accountId, string? subjectId)
    {
        var key = "codex-client:" + accountId.ToLowerInvariant();
        return string.IsNullOrWhiteSpace(subjectId)
            ? new GatewayAuthenticationPartition(key)
            : new GatewayAuthenticationPartition(key + ":subject:" +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subjectId))));
    }
}

public static class GatewayAuthenticationPartitionAccessor
{
    public static GatewayAuthenticationPartition? Get(HttpContext context)
        => context.Items.TryGetValue(typeof(GatewayAuthenticationPartition), out var value) ? value as GatewayAuthenticationPartition : null;

    internal static void Set(HttpContext context, GatewayAuthenticationPartition? partition)
    {
        if (partition is not null) context.Items[typeof(GatewayAuthenticationPartition)] = partition;
    }
}

/// <summary>
/// Checks the hash-only Local API Key stored in local application data, and
/// optionally the ChatGPT token a local Codex client presents when its
/// built-in provider is redirected to this gateway.
/// </summary>
public sealed class GatewayAuthenticator(
    GatewayRuntimeConfiguration configuration,
    OAuth.CodexClientTokenValidator codexClientTokenValidator,
    LocalApiKeyUsageTelemetryService usageTelemetry)
{
    // 高频请求下每个请求都写 LastUsedAt 会造成 SQLite 写放大；内存节流为每 Key 至多 60s 落库一次。
    private static readonly TimeSpan UsageFlushInterval = TimeSpan.FromSeconds(60);
    private static readonly long UsageFlushIntervalTimestampTicks = (long)(UsageFlushInterval.TotalSeconds * Stopwatch.Frequency);
    private static readonly long UsageRetryCooldownTimestampTicks = Stopwatch.Frequency;
    private readonly ConcurrentDictionary<string, UsageFlushState> _usageFlushById = new(StringComparer.Ordinal);

    private readonly GatewayRuntimeConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly LocalApiKeyUsageTelemetryService _usageTelemetry = usageTelemetry ?? throw new ArgumentNullException(nameof(usageTelemetry));
    private long _lastUsageCacheCleanupTimestamp;

    public Task<GatewayAuthenticationResult> AuthenticateAsync(HttpRequest request, CancellationToken cancellationToken = default)
        => AuthenticateCoreAsync(request, allowApiKeyHeader: false, allowCodexClientToken: true, cancellationToken);

    /// <summary>Authenticates only a configured Bearer Local API Key.</summary>
    public Task<GatewayAuthenticationResult> AuthenticateLocalApiKeyAsync(HttpRequest request, CancellationToken cancellationToken = default)
        => AuthenticateCoreAsync(request, allowApiKeyHeader: false, allowCodexClientToken: false, cancellationToken);

    /// <summary>
    /// Authentication variant for DSH's Anthropic-compatible web-search provider.
    /// It accepts either Authorization: Bearer or x-api-key; when both are present,
    /// they must contain the same value.
    /// </summary>
    public Task<GatewayAuthenticationResult> AuthenticateSearchCompatibilityAsync(HttpRequest request, CancellationToken cancellationToken = default)
        => AuthenticateCoreAsync(request, allowApiKeyHeader: true, allowCodexClientToken: true, cancellationToken);

    public Task<GatewayAuthenticationResult> AuthenticateAnthropicMessagesAsync(HttpRequest request, CancellationToken cancellationToken = default)
        => AuthenticateCoreAsync(request, allowApiKeyHeader: true, allowCodexClientToken: false, cancellationToken);

    private async Task<GatewayAuthenticationResult> AuthenticateCoreAsync(
        HttpRequest request,
        bool allowApiKeyHeader,
        bool allowCodexClientToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PruneExpiredUsageReservations(Stopwatch.GetTimestamp());
        request.HttpContext.Items.Remove(typeof(OAuth.CodexClientToken));
        request.HttpContext.Items.Remove(typeof(GatewayAuthenticationPartition));
        var bearerHeader = request.Headers.Authorization.ToString();
        var bearer = bearerHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? bearerHeader["Bearer ".Length..].Trim()
            : string.Empty;
        var apiKeyHeader = allowApiKeyHeader ? request.Headers["x-api-key"].ToString().Trim() : string.Empty;

        if (bearer.Length > 0 && apiKeyHeader.Length > 0 && !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(bearer),
                System.Text.Encoding.UTF8.GetBytes(apiKeyHeader)))
        {
            return new GatewayAuthenticationResult(GatewayAuthenticationStatus.InvalidKey);
        }

        var apiKey = bearer.Length > 0 ? bearer : apiKeyHeader;
        if (apiKey.Length == 0)
        {
            return new GatewayAuthenticationResult(GatewayAuthenticationStatus.MissingKey);
        }
        var matchedKey = _configuration.VerifyLocalApiKey(apiKey);
        if (matchedKey is not null)
        {
            request.HttpContext.Items[typeof(GatewayAuthenticationPartition)] =
                GatewayAuthenticationPartition.ForLocalApiKey(matchedKey.Id);
            Diagnostics.DiagnosticSession.Current?.Set("auth.kind", "local_api_key");
            Diagnostics.DiagnosticSession.Current?.Set("auth.partition.sha256", Diagnostics.DiagnosticSession.Fingerprint(GatewayAuthenticationPartition.ForLocalApiKey(matchedKey.Id).Key));
            if (ShouldFlushUsage(matchedKey.Id, out var reservation))
            {
                if (!_usageTelemetry.TryQueue(
                        matchedKey.Id,
                        DateTime.UtcNow,
                        result => CompleteUsageFlush(matchedKey.Id, reservation, result)))
                {
                    CompleteUsageFlush(matchedKey.Id, reservation, LocalApiKeyUsageWriteResult.Failed);
                }
            }

            return new GatewayAuthenticationResult(GatewayAuthenticationStatus.Authenticated);
        }

        if (allowCodexClientToken && _configuration.AcceptCodexClientToken &&
            await codexClientTokenValidator.ValidateAsync(request, cancellationToken).ConfigureAwait(false) is { } clientToken)
        {
            Diagnostics.DiagnosticSession.Current?.Set("auth.kind", "codex_client_token");
            request.HttpContext.Items[typeof(OAuth.CodexClientToken)] = clientToken;
            var partition = GatewayAuthenticationPartition.ForCodexClientToken(clientToken.AccountId, clientToken.SubjectId);
            request.HttpContext.Items[typeof(GatewayAuthenticationPartition)] = partition;
            Diagnostics.DiagnosticSession.Current?.Set("auth.partition.sha256", Diagnostics.DiagnosticSession.Fingerprint(partition.Key));
            return new GatewayAuthenticationResult(GatewayAuthenticationStatus.Authenticated);
        }

        return new GatewayAuthenticationResult(
            _configuration.HasEnabledLocalApiKey()
                ? GatewayAuthenticationStatus.InvalidKey
                : GatewayAuthenticationStatus.NotInitialized);
    }

    private bool ShouldFlushUsage(string keyId, out UsageFlushState reservation)
    {
        var now = Stopwatch.GetTimestamp();
        reservation = new UsageFlushState(now, isPending: true, isRetryCooldown: false);

        while (true)
        {
            if (_usageFlushById.TryGetValue(keyId, out var state))
            {
                var interval = state.IsRetryCooldown ? UsageRetryCooldownTimestampTicks : UsageFlushIntervalTimestampTicks;
                if (state.IsPending || now - state.Timestamp < interval)
                {
                    return false;
                }

                if (_usageFlushById.TryUpdate(keyId, reservation, state))
                {
                    return true;
                }

                continue;
            }

            if (_usageFlushById.TryAdd(keyId, reservation))
            {
                return true;
            }
        }
    }

    private void CompleteUsageFlush(string keyId, UsageFlushState reservation, LocalApiKeyUsageWriteResult result)
    {
        if (result == LocalApiKeyUsageWriteResult.Recorded)
        {
            _usageFlushById.TryUpdate(keyId, new UsageFlushState(Stopwatch.GetTimestamp(), isPending: false, isRetryCooldown: false), reservation);
        }
        else if (result == LocalApiKeyUsageWriteResult.KeyMissing)
        {
            RemoveUsageReservation(keyId, reservation);
        }
        else
        {
            _usageFlushById.TryUpdate(keyId, new UsageFlushState(Stopwatch.GetTimestamp(), isPending: false, isRetryCooldown: true), reservation);
        }
    }

    private void RemoveUsageReservation(string keyId, UsageFlushState reservation)
        => ((ICollection<KeyValuePair<string, UsageFlushState>>)_usageFlushById)
            .Remove(new KeyValuePair<string, UsageFlushState>(keyId, reservation));

    private void PruneExpiredUsageReservations(long now)
    {
        var previousCleanup = Volatile.Read(ref _lastUsageCacheCleanupTimestamp);
        if (previousCleanup != 0 && now - previousCleanup < UsageFlushIntervalTimestampTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastUsageCacheCleanupTimestamp, now, previousCleanup) != previousCleanup)
        {
            return;
        }

        foreach (var pair in _usageFlushById)
        {
            var interval = pair.Value.IsRetryCooldown ? UsageRetryCooldownTimestampTicks : UsageFlushIntervalTimestampTicks;
            if (!pair.Value.IsPending && now - pair.Value.Timestamp >= interval)
            {
                RemoveUsageReservation(pair.Key, pair.Value);
            }
        }
    }

    private sealed class UsageFlushState(long timestamp, bool isPending, bool isRetryCooldown)
    {
        public long Timestamp { get; } = timestamp;
        public bool IsPending { get; } = isPending;
        public bool IsRetryCooldown { get; } = isRetryCooldown;
    }
}
