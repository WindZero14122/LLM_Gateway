using System.Collections.Concurrent;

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

/// <summary>Checks the hash-only Local API Key stored in local application data.</summary>
public sealed class GatewayAuthenticator(
    GatewayRuntimeConfiguration configuration,
    ILogger<GatewayAuthenticator>? logger = null)
{
    // 高频请求下每个请求都写 LastUsedAt 会造成 SQLite 写放大；内存节流为每 Key 至多 60s 落库一次。
    private static readonly TimeSpan UsageFlushInterval = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastUsageFlushById = new(StringComparer.Ordinal);

    private readonly GatewayRuntimeConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly ILogger<GatewayAuthenticator>? _logger = logger;

    public async Task<GatewayAuthenticationResult> AuthenticateAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var bearer = request.Headers.Authorization.ToString();
        if (!bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return new GatewayAuthenticationResult(GatewayAuthenticationStatus.MissingKey);
        }

        var apiKey = bearer["Bearer ".Length..].Trim();
        // Treat an empty Bearer value as a missing credential. In particular,
        // do not pass it to the hash verifier, which expects a non-empty key
        // and can otherwise surface an ArgumentException as HTTP 500.
        if (apiKey.Length == 0)
        {
            return new GatewayAuthenticationResult(GatewayAuthenticationStatus.MissingKey);
        }

        var matchedKey = _configuration.VerifyLocalApiKey(apiKey);
        if (matchedKey is not null)
        {
            if (ShouldFlushUsage(matchedKey.Id))
            {
                try
                {
                    // Updating LastUsedAt is telemetry. A transient SQLite/DPAPI
                    // failure must not turn an otherwise valid request into a
                    // gateway failure.
                    await _configuration.RecordLocalApiKeyUseAsync(matchedKey.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger?.LogWarning(exception, "Could not update Local API key LastUsedAt; continuing authenticated request.");
                }
            }

            return new GatewayAuthenticationResult(GatewayAuthenticationStatus.Authenticated);
        }

        return new GatewayAuthenticationResult(
            _configuration.HasEnabledLocalApiKey()
                ? GatewayAuthenticationStatus.InvalidKey
                : GatewayAuthenticationStatus.NotInitialized);
    }

    private bool ShouldFlushUsage(string keyId)
    {
        var now = DateTimeOffset.UtcNow;
        var last = _lastUsageFlushById.GetValueOrDefault(keyId);
        if (now - last < UsageFlushInterval)
        {
            return false;
        }

        _lastUsageFlushById[keyId] = now;
        return true;
    }
}