using System.Net;
using System.Net.Http;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class ProviderNetworkSettingsAndProbeTests
{
    [Theory]
    [MemberData(nameof(NetworkModes))]
    public void Provider_network_settings_round_trip_all_modes(ProviderNetworkOptions options)
    {
        var json = ProviderNetworkSettings.Serialize(options);
        var restored = ProviderNetworkSettings.Deserialize(json);

        Assert.Equal(options.Normalize(), restored);
    }

    public static IEnumerable<object[]> NetworkModes =>
    [
        [ProviderNetworkOptions.Direct],
        [new ProviderNetworkOptions(ProviderProxyMode.System)],
        [new ProviderNetworkOptions(ProviderProxyMode.Explicit, "http://127.0.0.1:7890")]
    ];

    [Theory]
    [InlineData("{\"mode\":\"Explicit\",\"proxyUri\":\"http://user:secret@127.0.0.1:7890\"}")]
    [InlineData("{\"mode\":\"Explicit\",\"proxyUri\":\"ftp://127.0.0.1:21\"}")]
    [InlineData("{\"mode\":\"Explicit\",\"proxyUri\":\"http://127.0.0.1:7890/path\"}")]
    [InlineData("{\"mode\":\"Direct\",\"proxyUri\":\"http://127.0.0.1:7890\"}")]
    [InlineData("{\"mode\":\"invalid-mode\",\"proxyUri\":null}")]
    [InlineData("not json")]
    public void Provider_network_settings_reject_invalid_configuration(string json)
    {
        Assert.ThrowsAny<Exception>(() => ProviderNetworkSettings.Deserialize(json));
    }

    [Fact]
    public async Task Connection_probe_uses_public_get_without_authentication_or_inference()
    {
        HttpRequestMessage? observedRequest = null;
        var responseHandler = new RecordingHandler(request =>
        {
            observedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"model-a\"},{\"id\":\"model-b\"}]}", Encoding.UTF8, "application/json")
            };
        });
        using var resolver = new RecordingResolver(responseHandler);
        var probe = new CommandCodeConnectionProbe(resolver);

        var result = await probe.CheckAsync(
            new Uri("https://api.commandcode.ai/provider/v1"),
            new ProviderNetworkOptions(ProviderProxyMode.System));

        Assert.Equal("GET", observedRequest!.Method.Method);
        Assert.Equal("https://api.commandcode.ai/provider/v1/models", observedRequest.RequestUri!.AbsoluteUri);
        Assert.Null(observedRequest.Headers.Authorization);
        Assert.Null(observedRequest.Content);
        Assert.Equal(ProviderProxyMode.System, resolver.LastOptions!.Mode);
        Assert.Equal(ProviderHttpPurpose.Catalog, resolver.LastPurpose);
        Assert.Equal(200, result.HttpStatus);
        Assert.True(result.HasValidCatalog);
        Assert.Equal(2, result.ModelCount);
        Assert.Null(result.Diagnostic);
    }

    [Fact]
    public async Task Connection_probe_reports_non_success_status_without_parsing_a_catalog()
    {
        using var resolver = new RecordingResolver(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        var probe = new CommandCodeConnectionProbe(resolver);

        var result = await probe.CheckAsync(new Uri("https://api.commandcode.ai/provider/v1"), ProviderNetworkOptions.Direct);

        Assert.Equal(429, result.HttpStatus);
        Assert.False(result.HasValidCatalog);
        Assert.Null(result.ModelCount);
        Assert.Null(result.Diagnostic);
    }

    [Theory]
    [InlineData("{\"data\":[]}", true, 0)]
    [InlineData("not json", false, null)]
    [InlineData("{}", false, null)]
    [InlineData("{\"data\":{}}", false, null)]
    public async Task Connection_probe_distinguishes_valid_and_invalid_catalogs(string body, bool valid, int? expectedCount)
    {
        using var resolver = new RecordingResolver(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        var probe = new CommandCodeConnectionProbe(resolver);

        var result = await probe.CheckAsync(new Uri("https://api.commandcode.ai/provider/v1"), ProviderNetworkOptions.Direct);

        Assert.Equal(200, result.HttpStatus);
        Assert.Equal(valid, result.HasValidCatalog);
        Assert.Equal(expectedCount, result.ModelCount);
        Assert.Equal(valid ? null : "protocol_parse", result.Diagnostic?.FailureKind);
    }

    [Fact]
    public async Task Connection_probe_classifies_tls_failure_without_leaking_exception_messages()
    {
        using var resolver = new RecordingResolver(new RecordingHandler(_ => throw new HttpRequestException(
            HttpRequestError.SecureConnectionError,
            "TLS failure; token=do-not-leak",
            new IOException("unexpected EOF; token=do-not-leak"))));
        var probe = new CommandCodeConnectionProbe(resolver);

        var result = await probe.CheckAsync(new Uri("https://api.commandcode.ai/provider/v1"), ProviderNetworkOptions.Direct);

        Assert.Null(result.HttpStatus);
        Assert.False(result.HasValidCatalog);
        Assert.Equal("tls", result.Diagnostic?.FailureKind);
        Assert.Equal("TLS 握手未完成，连接被提前关闭。", result.Detail);
        Assert.DoesNotContain("do-not-leak", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RecordingResolver(HttpMessageHandler handler) : IProviderHttpClientResolver, IDisposable
    {
        private readonly HttpClient _client = new(handler, disposeHandler: true);
        public ProviderNetworkOptions? LastOptions { get; private set; }
        public ProviderHttpPurpose? LastPurpose { get; private set; }

        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
        {
            LastOptions = options;
            LastPurpose = purpose;
            return new ProviderHttpClientLease(_client);
        }

        public void Dispose() => _client.Dispose();
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
