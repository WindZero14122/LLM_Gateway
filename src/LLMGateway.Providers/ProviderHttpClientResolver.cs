using System.Collections.Concurrent;
using System.Net;
using LLMGateway.Core;

namespace LLMGateway.Providers;

public enum ProviderHttpPurpose
{
    Catalog = 0,
    ModelTest = 1,
    Inference = 2
}

public interface IProviderHttpClientResolver
{
    HttpClient GetClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose);
}

/// <summary>Creates and caches clients by immutable provider network settings and request purpose.</summary>
public sealed class ProviderHttpClientResolver : IProviderHttpClientResolver, IDisposable
{
    private readonly ConcurrentDictionary<ClientKey, Lazy<HttpClient>> _clients = new();
    private readonly Func<HttpMessageHandler, HttpMessageHandler>? _handlerDecorator;
    private volatile bool _disposed;

    public static ProviderHttpClientResolver Shared { get; } = new();

    public ProviderHttpClientResolver(Func<HttpMessageHandler, HttpMessageHandler>? handlerDecorator = null)
        => _handlerDecorator = handlerDecorator;

    public HttpClient GetClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(purpose))
        {
            throw new ArgumentOutOfRangeException(nameof(purpose));
        }

        var normalized = options.Normalize();
        var key = new ClientKey(normalized.Mode, normalized.ProxyUri, purpose);
        return _clients.GetOrAdd(key, _ => new Lazy<HttpClient>(
            () => CreateClient(normalized, purpose),
            LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private HttpClient CreateClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = options.Mode != ProviderProxyMode.Direct
        };
        if (options.Mode == ProviderProxyMode.Explicit)
        {
            handler.Proxy = new WebProxy(new Uri(options.ProxyUri!, UriKind.Absolute));
        }

        HttpMessageHandler finalHandler = handler;
        if (_handlerDecorator is not null)
        {
            finalHandler = _handlerDecorator(handler)
                ?? throw new InvalidOperationException("The HTTP handler decorator returned null.");
        }

        var client = new HttpClient(finalHandler, disposeHandler: true);
        client.Timeout = purpose switch
        {
            ProviderHttpPurpose.Catalog => TimeSpan.FromSeconds(30),
            ProviderHttpPurpose.ModelTest => TimeSpan.FromSeconds(120),
            ProviderHttpPurpose.Inference => Timeout.InfiniteTimeSpan,
            _ => throw new ArgumentOutOfRangeException(nameof(purpose))
        };
        return client;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var client in _clients.Values)
        {
            if (client.IsValueCreated)
            {
                client.Value.Dispose();
            }
        }
        _clients.Clear();
    }

    private readonly record struct ClientKey(ProviderProxyMode Mode, string? ProxyUri, ProviderHttpPurpose Purpose);
}
