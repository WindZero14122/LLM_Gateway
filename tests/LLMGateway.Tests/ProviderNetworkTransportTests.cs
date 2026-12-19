using System.Net;
using System.Net.Http;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class ProviderNetworkTransportTests
{
    [Fact]
    public void Resolver_caches_clients_by_normalized_options_and_purpose_with_expected_budgets()
    {
        var handlers = new List<HttpMessageHandler>();
        using var resolver = new ProviderHttpClientResolver(handler =>
        {
            handlers.Add(handler);
            return handler;
        });

        var explicitProxy = new ProviderNetworkOptions(ProviderProxyMode.Explicit, "http://127.0.0.1:7890");
        using var firstLease = resolver.AcquireClient(explicitProxy, ProviderHttpPurpose.Catalog);
        using var normalizedLease = resolver.AcquireClient(new ProviderNetworkOptions(ProviderProxyMode.Explicit, "HTTP://127.0.0.1:7890/"), ProviderHttpPurpose.Catalog);
        using var testLease = resolver.AcquireClient(explicitProxy, ProviderHttpPurpose.ModelTest);
        using var inferenceLease = resolver.AcquireClient(explicitProxy, ProviderHttpPurpose.Inference);
        var first = firstLease.Client;
        var normalized = normalizedLease.Client;
        var test = testLease.Client;
        var inference = inferenceLease.Client;

        Assert.Same(first, normalized);
        Assert.NotSame(first, test);
        Assert.NotSame(test, inference);
        Assert.Equal(TimeSpan.FromSeconds(30), first.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(120), test.Timeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, inference.Timeout);
        Assert.Equal(3, handlers.Count);

        var handler = Assert.IsType<SocketsHttpHandler>(handlers[0]);
        Assert.False(handler.AllowAutoRedirect);
        Assert.True(handler.UseProxy);
        Assert.Equal("http://127.0.0.1:7890/", handler.Proxy!.GetProxy(new Uri("https://example.test/"))!.AbsoluteUri);
        Assert.Equal(ProviderHttpTransportDefaults.ConnectTimeout, handler.ConnectTimeout);
        Assert.Equal(ProviderHttpTransportDefaults.PooledConnectionLifetime, handler.PooledConnectionLifetime);
        Assert.Equal(ProviderHttpTransportDefaults.PooledConnectionIdleTimeout, handler.PooledConnectionIdleTimeout);
    }

    [Fact]
    public void Special_text_pool_disables_cookies_and_redirects_without_changing_regular_inference()
    {
        var handlers = new List<SocketsHttpHandler>();
        using var resolver = new ProviderHttpClientResolver(handler =>
        {
            handlers.Add(Assert.IsType<SocketsHttpHandler>(handler));
            return handler;
        });
        var options = new ProviderNetworkOptions(ProviderProxyMode.System);
        using var regular = resolver.AcquireClient(options, ProviderHttpPurpose.Inference);
        using var special = resolver.AcquireClient(options, ProviderHttpPurpose.SpecialTextInference);
        using var reused = resolver.AcquireClient(options, ProviderHttpPurpose.SpecialTextInference);
        Assert.NotSame(regular.Client, special.Client);
        Assert.Same(special.Client, reused.Client);
        Assert.Equal(2, handlers.Count);
        Assert.True(handlers[0].UseCookies);
        Assert.False(handlers[1].UseCookies);
        Assert.False(handlers[1].AllowAutoRedirect);
        Assert.True(handlers[1].UseProxy);
        Assert.Equal(Timeout.InfiniteTimeSpan, special.Client.Timeout);
    }

    [Fact]
    public void Direct_and_system_modes_configure_handler_without_explicit_proxy()
    {
        var handlers = new List<HttpMessageHandler>();
        using var resolver = new ProviderHttpClientResolver(handler =>
        {
            handlers.Add(handler);
            return handler;
        });

        using var directLease = resolver.AcquireClient(ProviderNetworkOptions.Direct, ProviderHttpPurpose.Catalog);
        using var systemLease = resolver.AcquireClient(new ProviderNetworkOptions(ProviderProxyMode.System), ProviderHttpPurpose.Catalog);

        var direct = Assert.IsType<SocketsHttpHandler>(handlers[0]);
        var system = Assert.IsType<SocketsHttpHandler>(handlers[1]);
        Assert.False(direct.UseProxy);
        Assert.Null(direct.Proxy);
        Assert.True(system.UseProxy);
        Assert.Null(system.Proxy);
        Assert.All(handlers, item => Assert.False(Assert.IsType<SocketsHttpHandler>(item).AllowAutoRedirect));
    }

    [Fact]
    public void Resolver_passes_explicit_socks5_proxy_to_the_native_http_handler()
    {
        HttpMessageHandler? configuredHandler = null;
        using var resolver = new ProviderHttpClientResolver(handler =>
        {
            configuredHandler = handler;
            return handler;
        });

        using var lease = resolver.AcquireClient(
            new ProviderNetworkOptions(ProviderProxyMode.Explicit, "socks5://127.0.0.1:1080"),
            ProviderHttpPurpose.Catalog);

        var handler = Assert.IsType<SocketsHttpHandler>(configuredHandler);
        Assert.True(handler.UseProxy);
        Assert.Equal("socks5://127.0.0.1:1080/", handler.Proxy!.GetProxy(new Uri("https://example.test/"))!.AbsoluteUri);
    }

    [Fact]
    public void Resolver_bounds_cache_and_waits_for_active_leases_before_disposing_evicted_clients()
    {
        var trackingHandlers = new List<TrackingHandler>();
        using var resolver = new ProviderHttpClientResolver(handler =>
        {
            var tracking = new TrackingHandler(handler);
            trackingHandlers.Add(tracking);
            return tracking;
        }, maxCachedClients: 1);

        var first = resolver.AcquireClient(ProviderNetworkOptions.Direct, ProviderHttpPurpose.Catalog);
        using var second = resolver.AcquireClient(new ProviderNetworkOptions(ProviderProxyMode.System), ProviderHttpPurpose.Catalog);

        Assert.Equal(2, trackingHandlers.Count);
        Assert.False(trackingHandlers[0].IsDisposed);
        Assert.True(trackingHandlers[1].InnerHandler is SocketsHttpHandler);

        first.Dispose();

        Assert.True(trackingHandlers[0].IsDisposed);
        Assert.False(trackingHandlers[1].IsDisposed);
    }

    [Fact]
    public async Task Inference_sse_lease_keeps_evicted_client_alive_until_response_is_disposed()
    {
        var trackingHandlers = new List<TrackingHandler>();
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var proxy = builder.Build();
        proxy.Run(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.StartAsync();
            await context.Response.WriteAsync("data: first\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            streamStarted.TrySetResult();
            await continueStream.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        });
        await proxy.StartAsync();
        var proxyUri = new Uri(proxy.Urls.Single());
        using var resolver = new ProviderHttpClientResolver(handler =>
        {
            var tracking = new TrackingHandler(handler);
            trackingHandlers.Add(tracking);
            return tracking;
        }, maxCachedClients: 1);
        using var fallbackClient = new HttpClient(new RecordingHandler());
        var upstream = new OpenAiCompatibleUpstreamClient(fallbackClient, resolver);
        var proxyOptions = new ProviderNetworkOptions(ProviderProxyMode.Explicit, proxyUri.AbsoluteUri);
        var request = new UpstreamRequest(
            new Uri("http://upstream.example.test/v1/chat/completions"),
            "test-key",
            "{}",
            true,
            ExecutionContext: new UpstreamExecutionContext(
                ProviderKind.CommandCodeApiKey,
                "https://api.commandcode.ai/v1",
                NetworkOptions: proxyOptions));

        var response = await upstream.SendAsync(request);
        await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var replacementLease = resolver.AcquireClient(
            new ProviderNetworkOptions(ProviderProxyMode.Explicit, "http://127.0.0.1:7891"),
            ProviderHttpPurpose.Inference);

        Assert.True(trackingHandlers[0].InnerHandler is SocketsHttpHandler);
        Assert.False(trackingHandlers[0].IsDisposed);
        continueStream.TrySetResult();
        Assert.Equal("data: first\n\ndata: [DONE]\n\n", await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        response.Dispose();

        Assert.True(trackingHandlers[0].IsDisposed);
        Assert.False(trackingHandlers[1].IsDisposed);
    }

    [Fact]
    public async Task Resolver_reuses_connections_and_switches_to_the_new_proxy()
    {
        var firstProxyConnections = new System.Collections.Concurrent.ConcurrentBag<string>();
        var secondProxyConnections = new System.Collections.Concurrent.ConcurrentBag<string>();
        await using var firstProxy = await StartProxyAsync("first-proxy", firstProxyConnections);
        await using var secondProxy = await StartProxyAsync("second-proxy", secondProxyConnections);
        var upstreamUri = new Uri("http://upstream.example.test:8080/v1/models");
        using var resolver = new ProviderHttpClientResolver(maxCachedClients: 1);

        using (var firstLease = resolver.AcquireClient(
                   new ProviderNetworkOptions(ProviderProxyMode.Explicit, firstProxy.Urls.Single()), ProviderHttpPurpose.Catalog))
        {
            for (var i = 0; i < 3; i++)
            {
                using var response = await firstLease.Client.GetAsync(upstreamUri);
                Assert.Equal("first-proxy", await response.Content.ReadAsStringAsync());
            }
        }

        using (var secondLease = resolver.AcquireClient(
                   new ProviderNetworkOptions(ProviderProxyMode.Explicit, secondProxy.Urls.Single()), ProviderHttpPurpose.Catalog))
        {
            using var response = await secondLease.Client.GetAsync(upstreamUri);
            Assert.Equal("second-proxy", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(3, firstProxyConnections.Count);
        Assert.Single(firstProxyConnections.Distinct());
        Assert.Single(secondProxyConnections);

        static async Task<WebApplication> StartProxyAsync(string label, System.Collections.Concurrent.ConcurrentBag<string> connectionIds)
        {
            var proxyBuilder = WebApplication.CreateBuilder();
            proxyBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            proxyBuilder.Logging.ClearProviders();
            var app = proxyBuilder.Build();
            app.Run(context =>
            {
                connectionIds.Add(context.Connection.Id);
                return context.Response.WriteAsync(label);
            });
            await app.StartAsync();
            return app;
        }
    }

    [Fact]
    public async Task Pooled_connection_lifetime_allows_an_active_sse_then_reconnects_for_the_next_request()
    {
        var connectionIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var upstream = builder.Build();
        upstream.Run(async context =>
        {
            connectionIds.Enqueue(context.Connection.Id);
            if (context.Request.Path == "/stream")
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.StartAsync();
                await context.Response.WriteAsync("data: first\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                streamStarted.TrySetResult();
                await finishStream.Task.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                return;
            }

            await context.Response.WriteAsync("next");
        });
        await upstream.StartAsync();
        using var resolver = new ProviderHttpClientResolver(
            transportPolicy: ProviderHttpTransportPolicy.Default with
            {
                PooledConnectionLifetime = TimeSpan.FromMilliseconds(250)
            });
        using var lease = resolver.AcquireClient(ProviderNetworkOptions.Direct, ProviderHttpPurpose.Inference);
        var upstreamUri = new Uri(upstream.Urls.Single());

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(upstreamUri, "/stream"));
        using var response = await lease.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(400);
        finishStream.TrySetResult();
        Assert.Equal("data: first\n\ndata: [DONE]\n\n", await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        response.Dispose();

        using var nextResponse = await lease.Client.GetAsync(new Uri(upstreamUri, "/next"));
        Assert.Equal("next", await nextResponse.Content.ReadAsStringAsync());
        Assert.Equal(2, connectionIds.Count);
        Assert.NotEqual(connectionIds.ElementAt(0), connectionIds.ElementAt(1));
    }

    [Fact]
    public async Task Pooled_idle_timeout_closes_idle_connections_before_the_next_request()
    {
        var connectionIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var upstream = builder.Build();
        upstream.Run(context =>
        {
            connectionIds.Enqueue(context.Connection.Id);
            return context.Response.WriteAsync("ok");
        });
        await upstream.StartAsync();
        using var resolver = new ProviderHttpClientResolver(
            transportPolicy: ProviderHttpTransportPolicy.Default with
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMilliseconds(250)
            });
        using var lease = resolver.AcquireClient(ProviderNetworkOptions.Direct, ProviderHttpPurpose.Catalog);
        var upstreamUri = new Uri(upstream.Urls.Single());

        using (var firstResponse = await lease.Client.GetAsync(upstreamUri))
        {
            Assert.Equal("ok", await firstResponse.Content.ReadAsStringAsync());
        }

        await Task.Delay(TimeSpan.FromSeconds(2));

        using var secondResponse = await lease.Client.GetAsync(upstreamUri);
        Assert.Equal("ok", await secondResponse.Content.ReadAsStringAsync());
        Assert.Equal(2, connectionIds.Count);
        Assert.NotEqual(connectionIds.ElementAt(0), connectionIds.ElementAt(1));
    }

    [Fact]
    public void Resolver_reclaims_clients_after_sustained_proxy_configuration_churn()
    {
        const int cacheCapacity = 4;
        const int configurationCount = 256;
        var trackingHandlers = new List<TrackingHandler>();
        using var resolver = new ProviderHttpClientResolver(handler =>
        {
            var tracking = new TrackingHandler(handler);
            trackingHandlers.Add(tracking);
            return tracking;
        }, maxCachedClients: cacheCapacity);

        for (var i = 0; i < configurationCount; i++)
        {
            using var lease = resolver.AcquireClient(
                new ProviderNetworkOptions(ProviderProxyMode.Explicit, $"http://127.0.0.1:{10000 + i}"),
                ProviderHttpPurpose.Catalog);
        }

        Assert.Equal(configurationCount, trackingHandlers.Count);
        Assert.Equal(configurationCount - cacheCapacity, trackingHandlers.Count(handler => handler.IsDisposed));
        Assert.Equal(cacheCapacity, trackingHandlers.Count(handler => !handler.IsDisposed));

        resolver.Dispose();

        Assert.All(trackingHandlers, handler => Assert.True(handler.IsDisposed));
    }

    [Theory]
    [InlineData("ftp://proxy.example:21")]
    [InlineData("http://user:secret@proxy.example:8080")]
    [InlineData("http://proxy.example:8080/path")]
    [InlineData("http://proxy.example:8080/?token=secret")]
    [InlineData("http://proxy.example:8080/#fragment")]
    public void Explicit_proxy_rejects_unsupported_or_sensitive_uri_components(string proxyUri)
    {
        var options = new ProviderNetworkOptions(ProviderProxyMode.Explicit, proxyUri);
        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    [Fact]
    public void Transport_classifier_identifies_tls_eof_without_echoing_exception_text()
    {
        var ex = new HttpRequestException("The SSL connection could not be established; key=do-not-leak", new IOException("unexpected EOF; token=secret"));
        var diagnostic = ProviderTransportFailureClassifier.Classify(ex);

        Assert.Equal("tls", diagnostic.FailureKind);
        Assert.Equal("TLS 握手未完成，连接被提前关闭。", diagnostic.Detail);
        Assert.DoesNotContain("secret", diagnostic.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(IOException), diagnostic.ExceptionTypes!);
    }

    [Fact]
    public void Transport_classifier_does_not_treat_response_ended_as_tls()
    {
        var ex = new HttpRequestException(HttpRequestError.ResponseEnded, "response ended", new IOException("stream ended"));

        var diagnostic = ProviderTransportFailureClassifier.Classify(ex);

        Assert.Equal("connect", diagnostic.FailureKind);
        Assert.Equal("ResponseEnded", diagnostic.HttpRequestError);
    }

    [Fact]
    public void Transport_classifier_leaves_ordinary_io_interruption_unclassified()
    {
        var ex = new HttpRequestException("request ended", new IOException("stream ended"));

        var diagnostic = ProviderTransportFailureClassifier.Classify(ex);

        Assert.Equal("unknown", diagnostic.FailureKind);
    }

    [Fact]
    public void Http_diagnostic_keeps_only_safe_code_and_type_not_body_or_fake_token()
    {
        const string body = "{\"error\":{\"code\":\"invalid_model\",\"type\":\"invalid_request_error\",\"message\":\"token=super-secret\"}}";
        var diagnostic = ProviderTransportFailureClassifier.FromHttp(400, body);

        Assert.Equal("http_error", diagnostic.FailureKind);
        Assert.Equal("invalid_model", diagnostic.DiagnosticCode);
        Assert.Equal("invalid_request_error", diagnostic.ErrorType);
        Assert.DoesNotContain("super-secret", diagnostic.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("super-secret", diagnostic.DiagnosticCode, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Http_diagnostic_drops_unrecognized_code_and_type_even_when_they_are_ascii()
    {
        const string body = "{\"error\":{\"code\":\"sk-secret-value\",\"type\":\"sk-secret-value\",\"message\":\"private\"}}";

        var diagnostic = ProviderTransportFailureClassifier.FromHttp(400, body);

        Assert.Null(diagnostic.DiagnosticCode);
        Assert.Null(diagnostic.ErrorType);
        Assert.DoesNotContain("secret", diagnostic.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private", diagnostic.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Legacy_typed_client_keeps_using_its_injected_handler_for_direct_CommandCode()
    {
        var legacyHandler = new RecordingHandler();
        using var legacyClient = new HttpClient(legacyHandler);
        var resolver = new ThrowingResolver();
        var sut = new OpenAiCompatibleUpstreamClient(legacyClient, resolver);
        var request = new UpstreamRequest(
            new Uri("https://api.commandcode.ai/provider/v1/chat/completions"),
            "test-key",
            "{}",
            false,
            ExecutionContext: new UpstreamExecutionContext(
                ProviderKind.CommandCodeApiKey,
                "https://api.commandcode.ai/provider/v1",
                NetworkOptions: ProviderNetworkOptions.Direct));

        using var response = await sut.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.Message.StatusCode);
        Assert.Equal(1, legacyHandler.CallCount);
        Assert.Equal(0, resolver.CallCount);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ThrowingResolver : IProviderHttpClientResolver
    {
        public int CallCount { get; private set; }

        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
        {
            CallCount++;
            throw new InvalidOperationException("The resolver must not be used for direct legacy requests.");
        }
    }

    private sealed class TrackingHandler(
        HttpMessageHandler innerHandler,
        Func<HttpRequestMessage, HttpResponseMessage>? responder = null) : DelegatingHandler(innerHandler)
    {
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder is null
                ? base.SendAsync(request, cancellationToken)
                : Task.FromResult(responder(request));

        protected override void Dispose(bool disposing)
        {
            Interlocked.Exchange(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }
}
