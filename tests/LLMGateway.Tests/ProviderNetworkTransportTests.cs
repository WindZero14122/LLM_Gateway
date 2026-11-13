using System.Net;
using System.Net.Http;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers;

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
        var first = resolver.GetClient(explicitProxy, ProviderHttpPurpose.Catalog);
        var normalized = resolver.GetClient(new ProviderNetworkOptions(ProviderProxyMode.Explicit, "HTTP://127.0.0.1:7890/"), ProviderHttpPurpose.Catalog);
        var test = resolver.GetClient(explicitProxy, ProviderHttpPurpose.ModelTest);
        var inference = resolver.GetClient(explicitProxy, ProviderHttpPurpose.Inference);

        Assert.Same(first, normalized);
        Assert.NotSame(first, test);
        Assert.NotSame(test, inference);
        Assert.Equal(TimeSpan.FromSeconds(30), first.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(120), test.Timeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, inference.Timeout);
        Assert.Equal(3, handlers.Count);

        var handler = Assert.IsType<HttpClientHandler>(handlers[0]);
        Assert.False(handler.AllowAutoRedirect);
        Assert.True(handler.UseProxy);
        Assert.Equal("http://127.0.0.1:7890/", handler.Proxy!.GetProxy(new Uri("https://example.test/"))!.AbsoluteUri);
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

        _ = resolver.GetClient(ProviderNetworkOptions.Direct, ProviderHttpPurpose.Catalog);
        _ = resolver.GetClient(new ProviderNetworkOptions(ProviderProxyMode.System), ProviderHttpPurpose.Catalog);

        var direct = Assert.IsType<HttpClientHandler>(handlers[0]);
        var system = Assert.IsType<HttpClientHandler>(handlers[1]);
        Assert.False(direct.UseProxy);
        Assert.Null(direct.Proxy);
        Assert.True(system.UseProxy);
        Assert.Null(system.Proxy);
        Assert.All(handlers, item => Assert.False(Assert.IsType<HttpClientHandler>(item).AllowAutoRedirect));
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

        _ = resolver.GetClient(
            new ProviderNetworkOptions(ProviderProxyMode.Explicit, "socks5://127.0.0.1:1080"),
            ProviderHttpPurpose.Catalog);

        var handler = Assert.IsType<HttpClientHandler>(configuredHandler);
        Assert.True(handler.UseProxy);
        Assert.Equal("socks5://127.0.0.1:1080/", handler.Proxy!.GetProxy(new Uri("https://example.test/"))!.AbsoluteUri);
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

        public HttpClient GetClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
        {
            CallCount++;
            throw new InvalidOperationException("The resolver must not be used for direct legacy requests.");
        }
    }
}
