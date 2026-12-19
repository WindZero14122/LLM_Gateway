using System.Net;
using LLMGateway.Core;

namespace LLMGateway.Providers;

public enum ProviderHttpPurpose
{
    Catalog = 0,
    ModelTest = 1,
    Inference = 2,
    SpecialTextInference = 3
}

public interface IProviderHttpClientResolver
{
    ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose);
}

public sealed class ProviderHttpClientLease : IDisposable
{
    private Action? _release;

    public ProviderHttpClientLease(HttpClient client)
        : this(client, null)
    {
    }

    internal ProviderHttpClientLease(HttpClient client, Action? release)
    {
        Client = client ?? throw new ArgumentNullException(nameof(client));
        _release = release;
    }

    public HttpClient Client { get; }

    internal ProviderHttpClientLease Transfer()
        => new(Client, Interlocked.Exchange(ref _release, null));

    public void Dispose()
        => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>Creates and caches clients by normalized network settings and request purpose.</summary>
public sealed class ProviderHttpClientResolver : IProviderHttpClientResolver, IDisposable
{
    public const int DefaultMaxCachedClients = 64;

    private readonly object _sync = new();
    private readonly Dictionary<ClientKey, ClientEntry> _clients = [];
    private readonly LinkedList<ClientKey> _leastRecentlyUsed = [];
    private readonly HashSet<ClientEntry> _retiredEntries = [];
    private readonly Func<HttpMessageHandler, HttpMessageHandler>? _handlerDecorator;
    private readonly int _maxCachedClients;
    private readonly ProviderHttpTransportPolicy _transportPolicy;
    private bool _disposed;

    public static ProviderHttpClientResolver Shared { get; } = new();

    public ProviderHttpClientResolver(
        Func<HttpMessageHandler, HttpMessageHandler>? handlerDecorator = null,
        int maxCachedClients = DefaultMaxCachedClients,
        ProviderHttpTransportPolicy? transportPolicy = null)
    {
        if (maxCachedClients <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedClients));
        }

        _handlerDecorator = handlerDecorator;
        _maxCachedClients = maxCachedClients;
        _transportPolicy = transportPolicy ?? ProviderHttpTransportPolicy.Default;
        _transportPolicy.Validate();
    }

    public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(purpose))
        {
            throw new ArgumentOutOfRangeException(nameof(purpose));
        }

        var normalized = options.Normalize();
        var key = new ClientKey(normalized.Mode, normalized.ProxyUri, purpose);
        List<HttpClient>? clientsToDispose = null;
        ProviderHttpClientLease lease;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_clients.TryGetValue(key, out var entry))
            {
                entry = new ClientEntry(CreateClient(normalized, purpose));
                entry.Node = _leastRecentlyUsed.AddFirst(key);
                _clients.Add(key, entry);
            }
            else
            {
                _leastRecentlyUsed.Remove(entry.Node!);
                entry.Node = _leastRecentlyUsed.AddFirst(key);
            }

            entry.LeaseCount++;
            lease = new ProviderHttpClientLease(entry.Client, () => Release(entry));

            while (_clients.Count > _maxCachedClients)
            {
                var leastRecentKey = _leastRecentlyUsed.Last!.Value;
                var leastRecentEntry = _clients[leastRecentKey];
                _clients.Remove(leastRecentKey);
                _leastRecentlyUsed.RemoveLast();
                var client = Retire(leastRecentEntry);
                if (client is not null)
                {
                    (clientsToDispose ??= []).Add(client);
                }
            }
        }

        DisposeClients(clientsToDispose);
        return lease;
    }

    private HttpClient CreateClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
    {
        IWebProxy? proxy = options.Mode == ProviderProxyMode.Explicit
            ? new WebProxy(new Uri(options.ProxyUri!, UriKind.Absolute))
            : null;
        var handler = ProviderHttpTransportDefaults.CreateSocketsHttpHandler(
            useProxy: options.Mode != ProviderProxyMode.Direct,
            proxy: proxy,
            policy: _transportPolicy);
        // These explicit embedding/rerank requests carry only their own bearer credential.
        // The pool may be reused but must never retain upstream cookies.
        if (purpose == ProviderHttpPurpose.SpecialTextInference)
            handler.UseCookies = false;

        HttpMessageHandler finalHandler;
        try
        {
            finalHandler = _handlerDecorator is null
                ? handler
                : _handlerDecorator(handler) ?? throw new InvalidOperationException("The HTTP handler decorator returned null.");
        }
        catch
        {
            handler.Dispose();
            throw;
        }

        var client = new HttpClient(finalHandler, disposeHandler: true)
        {
            Timeout = purpose switch
            {
                ProviderHttpPurpose.Catalog => TimeSpan.FromSeconds(30),
                ProviderHttpPurpose.ModelTest => TimeSpan.FromSeconds(120),
                ProviderHttpPurpose.Inference or ProviderHttpPurpose.SpecialTextInference => Timeout.InfiniteTimeSpan,
                _ => throw new ArgumentOutOfRangeException(nameof(purpose))
            }
        };
        return client;
    }

    private void Release(ClientEntry entry)
    {
        HttpClient? clientToDispose = null;
        lock (_sync)
        {
            if (entry.LeaseCount == 0)
            {
                return;
            }

            entry.LeaseCount--;
            if (entry.IsRetired && entry.LeaseCount == 0 && _retiredEntries.Remove(entry))
            {
                clientToDispose = entry.Client;
            }
        }

        clientToDispose?.Dispose();
    }

    private HttpClient? Retire(ClientEntry entry)
    {
        entry.IsRetired = true;
        if (entry.LeaseCount != 0)
        {
            _retiredEntries.Add(entry);
            return null;
        }

        return entry.Client;
    }

    public void Dispose()
    {
        List<HttpClient>? clientsToDispose = null;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _clients.Values)
            {
                var client = Retire(entry);
                if (client is not null)
                {
                    (clientsToDispose ??= []).Add(client);
                }
            }

            _clients.Clear();
            _leastRecentlyUsed.Clear();
        }

        DisposeClients(clientsToDispose);
    }

    private static void DisposeClients(List<HttpClient>? clients)
    {
        if (clients is null)
        {
            return;
        }

        foreach (var client in clients)
        {
            client.Dispose();
        }
    }

    private readonly record struct ClientKey(ProviderProxyMode Mode, string? ProxyUri, ProviderHttpPurpose Purpose);

    private sealed class ClientEntry(HttpClient client)
    {
        public HttpClient Client { get; } = client;
        public LinkedListNode<ClientKey>? Node { get; set; }
        public int LeaseCount { get; set; }
        public bool IsRetired { get; set; }
    }
}
