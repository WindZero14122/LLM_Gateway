using System.Net;

namespace LLMGateway.Providers;

public sealed record ProviderHttpTransportPolicy(
    TimeSpan ConnectTimeout,
    TimeSpan PooledConnectionLifetime,
    TimeSpan PooledConnectionIdleTimeout)
{
    public static ProviderHttpTransportPolicy Default { get; } = new(
        TimeSpan.FromSeconds(15),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(2));

    public void Validate()
    {
        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
        if (PooledConnectionLifetime <= TimeSpan.Zero || PooledConnectionLifetime == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(PooledConnectionLifetime));
        if (PooledConnectionIdleTimeout <= TimeSpan.Zero || PooledConnectionIdleTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(PooledConnectionIdleTimeout));
    }
}

public static class ProviderHttpTransportDefaults
{
    public static TimeSpan ConnectTimeout => ProviderHttpTransportPolicy.Default.ConnectTimeout;
    public static TimeSpan PooledConnectionLifetime => ProviderHttpTransportPolicy.Default.PooledConnectionLifetime;
    public static TimeSpan PooledConnectionIdleTimeout => ProviderHttpTransportPolicy.Default.PooledConnectionIdleTimeout;

    public static SocketsHttpHandler CreateSocketsHttpHandler(
        bool useProxy,
        IWebProxy? proxy = null,
        bool allowAutoRedirect = false,
        DecompressionMethods automaticDecompression = DecompressionMethods.None,
        ProviderHttpTransportPolicy? policy = null)
    {
        policy ??= ProviderHttpTransportPolicy.Default;
        policy.Validate();
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            UseProxy = useProxy,
            Proxy = proxy,
            AutomaticDecompression = automaticDecompression,
            ConnectTimeout = policy.ConnectTimeout,
            PooledConnectionLifetime = policy.PooledConnectionLifetime,
            PooledConnectionIdleTimeout = policy.PooledConnectionIdleTimeout
        };
    }
}
