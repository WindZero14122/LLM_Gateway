using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class CommandCodeTransportRecoveryTests
{
    [Fact]
    public async Task Unknown_send_failure_recovers_once_with_identical_payload_and_safe_diagnostics()
    {
        var bodies = new List<string>();
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(token));
            if (bodies.Count == 1) throw new HttpRequestException("PRIVATE_ERROR_BODY");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }));
        var collector = new UpstreamAttemptCollector();
        var observer = new Observer();
        var previous = DiagnosticExecution.Current;
        DiagnosticExecution.Current = observer;
        try
        {
            using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(collector));
            Assert.Equal(200, response.StatusCode);
        }
        finally { DiagnosticExecution.Current = previous; }

        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
        Assert.Collection(collector.Attempts,
            a => { Assert.Equal(0, a.StatusCode); Assert.Equal("Unknown", a.FailureReason); },
            a => { Assert.Equal(200, a.StatusCode); Assert.Null(a.FailureReason); });
        Assert.Equal(new string?[] { "Unknown", null }, observer.Reasons);
    }

    [Fact]
    public async Task Repeated_unknown_failure_stops_after_two_sends()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            throw new HttpRequestException("PRIVATE_ERROR_BODY");
        }));
        var collector = new UpstreamAttemptCollector();
        await Assert.ThrowsAsync<HttpRequestException>(() => new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(collector)));
        Assert.Equal(2, sends);
        Assert.Equal(2, collector.Attempts.Count);
        Assert.All(collector.Attempts, a => Assert.Equal("Unknown", a.FailureReason));
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError, true)]
    [InlineData(HttpRequestError.ResponseEnded, true)]
    [InlineData(HttpRequestError.Unknown, false)]
    [InlineData(HttpRequestError.SecureConnectionError, false)]
    [InlineData(HttpRequestError.NameResolutionError, false)]
    [InlineData(HttpRequestError.InvalidResponse, false)]
    [InlineData(HttpRequestError.ConfigurationLimitExceeded, false)]
    public void Typed_errors_obey_total_retry_budget(HttpRequestError error, bool retryAtBudget)
    {
        var exception = new HttpRequestException(error, "PRIVATE_ERROR_BODY");
        Assert.Equal(retryAtBudget, CommandCodeRequestPolicy.ShouldRetryTransport(exception, CommandCodeRequestPolicy.MaxRetries));
        Assert.False(CommandCodeRequestPolicy.ShouldRetryTransport(exception, CommandCodeRequestPolicy.MaxRetries + 1));
        Assert.Equal(error.ToString(), CommandCodeRequestPolicy.GetTransportFailureReason(exception));
    }

    [Fact]
    public async Task Connection_error_recovers_before_headers()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            if (++sends == 1) throw new HttpRequestException(HttpRequestError.ConnectionError, "PRIVATE_ERROR_BODY");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        var collector = new UpstreamAttemptCollector();
        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(collector));
        Assert.Equal(2, sends);
        Assert.Equal("ConnectionError", collector.Attempts[0].FailureReason);
    }

    [Fact]
    public async Task Repeated_tls_handshake_socket_reset_stops_after_two_sends()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                "PRIVATE_ERROR_BODY",
                new AuthenticationException("PRIVATE_TLS_DETAIL",
                    new IOException("PRIVATE_IO", new SocketException((int)SocketError.ConnectionReset))));
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(new UpstreamAttemptCollector())));
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task Transient_tls_handshake_reset_recovers_before_headers()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            if (++sends == 1)
            {
                throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                    "PRIVATE_ERROR_BODY",
                    new AuthenticationException("PRIVATE_TLS_DETAIL",
                        new IOException("PRIVATE_IO", new SocketException((int)SocketError.ConnectionReset))));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        var collector = new UpstreamAttemptCollector();

        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(collector));

        Assert.Equal((int)HttpStatusCode.OK, (int)response.StatusCode);
        Assert.Equal(2, sends);
        Assert.Collection(collector.Attempts,
            attempt => Assert.Equal("SecureConnectionError", attempt.FailureReason),
            attempt => Assert.Null(attempt.FailureReason));
    }

    [Fact]
    public async Task Tls_authentication_failure_without_socket_evidence_does_not_retry()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                "PRIVATE_ERROR_BODY",
                new AuthenticationException("PRIVATE_CERT"));
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(new UpstreamAttemptCollector())));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task Repeated_typed_tls_failure_without_socket_evidence_stops_after_two_sends()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "PRIVATE_ERROR_BODY");
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(new UpstreamAttemptCollector())));
        Assert.Equal(2, sends);
    }

    [Fact]
    public void Permanent_tls_evidence_does_not_retry()
    {
        var protocolFailure = new HttpRequestException(HttpRequestError.SecureConnectionError,
            "PRIVATE_ERROR_BODY", new IOException("PRIVATE_TLS_DETAIL"));
        var certificateFailure = new HttpRequestException(HttpRequestError.SecureConnectionError,
            "PRIVATE_ERROR_BODY", new AuthenticationException("PRIVATE_CERT"));

        Assert.False(CommandCodeRequestPolicy.ShouldRetryTransport(protocolFailure, 1));
        Assert.False(CommandCodeRequestPolicy.ShouldRetryTransport(certificateFailure, 1));
    }

    [Fact]
    public async Task Typed_tls_failure_without_socket_evidence_recovers_once_before_headers()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            if (++sends == 1)
            {
                throw new HttpRequestException(HttpRequestError.SecureConnectionError, "PRIVATE_ERROR_BODY");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        var collector = new UpstreamAttemptCollector();

        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(collector));

        Assert.Equal((int)HttpStatusCode.OK, (int)response.StatusCode);
        Assert.Equal(2, sends);
        Assert.Collection(collector.Attempts,
            attempt => Assert.Equal("SecureConnectionError", attempt.FailureReason),
            attempt => Assert.Null(attempt.FailureReason));
    }

    [Fact]
    public void Wrapped_errors_use_enum_evidence_and_never_retry_authentication_or_cancellation()
    {
        var socket = new HttpRequestException("PRIVATE_ERROR_BODY", new IOException("PRIVATE_PATH", new SocketException((int)SocketError.ConnectionReset)));
        Assert.Equal("Socket_ConnectionReset", CommandCodeRequestPolicy.GetTransportFailureReason(socket));
        Assert.True(CommandCodeRequestPolicy.ShouldRetryTransport(socket, 2));
        var ended = new HttpRequestException("PRIVATE_ERROR_BODY", new HttpIOException(HttpRequestError.ResponseEnded, "PRIVATE_ERROR_BODY"));
        Assert.Equal("ResponseEnded", CommandCodeRequestPolicy.GetTransportFailureReason(ended));
        Assert.True(CommandCodeRequestPolicy.ShouldRetryTransport(ended, 2));
        var auth = new HttpRequestException("PRIVATE_ERROR_BODY", new AuthenticationException("PRIVATE_CERT"));
        Assert.Equal("SecureConnectionError", CommandCodeRequestPolicy.GetTransportFailureReason(auth));
        Assert.False(CommandCodeRequestPolicy.ShouldRetryTransport(auth, 1));
        var typedTls = new HttpRequestException(HttpRequestError.SecureConnectionError, "PRIVATE_ERROR_BODY");
        Assert.Equal("SecureConnectionError", CommandCodeRequestPolicy.GetTransportFailureReason(typedTls));
        Assert.True(CommandCodeRequestPolicy.ShouldRetryTransport(typedTls, 1));
        Assert.False(CommandCodeRequestPolicy.ShouldRetryTransport(typedTls, 2));
        var cancelled = new HttpRequestException("PRIVATE_ERROR_BODY", new OperationCanceledException());
        Assert.Equal("cancelled", CommandCodeRequestPolicy.GetTransportFailureReason(cancelled));
        Assert.False(CommandCodeRequestPolicy.ShouldRetryTransport(cancelled, 1));
        Assert.False(CommandCodeRequestPolicy.ShouldRetryTransport(new HttpRequestException("HTTP error", null, HttpStatusCode.Unauthorized), 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_disabled_or_other_provider_does_not_retry(bool otherProvider)
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            throw new HttpRequestException("PRIVATE_ERROR_BODY");
        }));
        var request = Request(new UpstreamAttemptCollector());
        request = request with { ExecutionContext = request.ExecutionContext! with
        {
            Kind = otherProvider ? ProviderKind.OpenAiCompatibleApiKey : ProviderKind.CommandCodeApiKey,
            BaseUrl = otherProvider ? "https://other.invalid/v1" : request.ExecutionContext.BaseUrl,
            AllowRetry = otherProvider
        } };
        await Assert.ThrowsAsync<HttpRequestException>(() => new OpenAiCompatibleUpstreamClient(client).SendAsync(request));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task Cancellation_during_recovery_stops_without_another_send()
    {
        using var cancellation = new CancellationTokenSource();
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            cancellation.Cancel();
            throw new HttpRequestException("PRIVATE_ERROR_BODY");
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(new UpstreamAttemptCollector()), cancellation.Token));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task Body_failure_after_headers_never_resends_request()
    {
        var sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new FailingContent() });
        }));
        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(Request(new UpstreamAttemptCollector()));
        await Assert.ThrowsAsync<HttpRequestException>(() => response.Content.ReadAsStringAsync());
        Assert.Equal(1, sends);
    }

    private static UpstreamRequest Request(UpstreamAttemptCollector collector) => new(
        new Uri("https://api.commandcode.ai/provider/v1/responses"), "fixture-key",
        """{"model":"deepseek/deepseek-v4.1-flash","stream":false,"input":[]}""", false,
        ExecutionContext: new UpstreamExecutionContext(ProviderKind.CommandCodeApiKey,
            "https://api.commandcode.ai/provider/v1", "deepseek/deepseek-v4.1-flash", UpstreamProtocol.Responses, AttemptCollector: collector));

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class Observer : IDiagnosticObserver
    {
        public List<string?> Reasons { get; } = [];
        public void CaptureRequest(string json, string stage) { }
        public Action<int, long, string?, string?> BeginAttempt(string kind, string endpoint, string? model, string? protocol, string json)
            => (_, _, reason, _) => Reasons.Add(reason);
    }

    private sealed class FailingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new HttpRequestException(HttpRequestError.ResponseEnded, "PRIVATE_ERROR_BODY");
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
