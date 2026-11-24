using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using LLMGateway.Core;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class OpenAiCompatibleResponsesTlsRetryTests
{
    [Fact]
    public async Task Explicit_tls_socket_reset_recovers_once_with_identical_request()
    {
        using var handler = new SequencedHandler(
            () => throw TlsReset(),
            () => JsonResponse("""{"id":"resp-ok","status":"completed"}"""));
        using var http = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();

        using var response = await new OpenAiCompatibleUpstreamClient(http)
            .SendAsync(CreateRequest(attempts));

        Assert.Equal((int)HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.Equal(handler.Requests[0].Authorization, handler.Requests[1].Authorization);
        Assert.Equal(handler.Requests[0].ContentType, handler.Requests[1].ContentType);
        Assert.Equal(handler.Requests[0].Accept, handler.Requests[1].Accept);
        Assert.Collection(attempts.Attempts,
            attempt =>
            {
                Assert.Equal("tls_socket_reset", attempt.FailureReason);
                Assert.True(attempt.RetryScheduled);
            },
            attempt =>
            {
                Assert.Null(attempt.FailureReason);
                Assert.False(attempt.RetryScheduled);
            });
    }

    [Fact]
    public async Task Repeated_tls_socket_reset_stops_after_two_sends()
    {
        using var handler = new SequencedHandler(() => throw TlsReset(), () => throw TlsReset());
        using var http = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new OpenAiCompatibleUpstreamClient(http).SendAsync(CreateRequest(attempts)));

        Assert.Equal(HttpRequestError.SecureConnectionError, exception.HttpRequestError);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Collection(attempts.Attempts,
            attempt =>
            {
                Assert.Equal("tls_socket_reset", attempt.FailureReason);
                Assert.True(attempt.RetryScheduled);
            },
            attempt =>
            {
                Assert.Equal("tls_socket_reset", attempt.FailureReason);
                Assert.False(attempt.RetryScheduled);
            });
    }

    [Theory]
    [MemberData(nameof(NonRetryableTlsFailures))]
    public async Task Authentication_or_unclassified_tls_failure_is_not_replayed(Exception failure)
    {
        using var handler = new SequencedHandler(() => throw failure, () => JsonResponse("{}"));
        using var http = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new OpenAiCompatibleUpstreamClient(http).SendAsync(CreateRequest(attempts)));

        Assert.Single(handler.Requests);
        Assert.False(Assert.Single(attempts.Attempts).RetryScheduled);
    }

    [Fact]
    public async Task Cancellation_during_tls_retry_backoff_does_not_send_again()
    {
        using var handler = new SequencedHandler(() => throw TlsReset(), () => JsonResponse("{}"));
        using var http = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var attempts = new UpstreamAttemptCollector();

        var send = new OpenAiCompatibleUpstreamClient(http).SendAsync(CreateRequest(attempts), cancellation.Token);
        Assert.True(SpinWait.SpinUntil(() => attempts.Attempts.Count == 1, TimeSpan.FromSeconds(2)));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.Single(handler.Requests);
        Assert.True(Assert.Single(attempts.Attempts).RetryScheduled);
    }

    [Fact]
    public async Task Disabled_context_stays_single_and_command_code_uses_existing_policy()
    {
        using var directHandler = new SequencedHandler(() => throw TlsReset(), () => JsonResponse("{}"));
        using var directHttp = new HttpClient(directHandler);
        var directAttempts = new UpstreamAttemptCollector();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new OpenAiCompatibleUpstreamClient(directHttp).SendAsync(CreateRequest(directAttempts, enabled: false)));
        Assert.Single(directHandler.Requests);

        using var commandCodeHandler = new SequencedHandler(() => throw TlsReset(), () => JsonResponse("{}"));
        using var commandCodeHttp = new HttpClient(commandCodeHandler);
        var commandCodeAttempts = new UpstreamAttemptCollector();
        using var commandCodeResponse = await new OpenAiCompatibleUpstreamClient(commandCodeHttp).SendAsync(CreateRequest(
                commandCodeAttempts,
                enabled: true,
                kind: ProviderKind.CommandCodeApiKey,
                baseUrl: "https://api.commandcode.ai/v1"));
        Assert.Equal((int)HttpStatusCode.OK, commandCodeResponse.StatusCode);
        Assert.Equal(2, commandCodeHandler.Requests.Count);
        Assert.All(commandCodeAttempts.Attempts, attempt => Assert.False(attempt.RetryScheduled));
    }

    [Fact]
    public async Task Prior_candidate_send_does_not_grant_a_fresh_tls_retry_budget()
    {
        using var handler = new SequencedHandler(
            () => new HttpResponseMessage(HttpStatusCode.NotFound),
            () => throw TlsReset(),
            () => JsonResponse("{}"));
        using var http = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();
        var sut = new OpenAiCompatibleUpstreamClient(http);
        var request = CreateRequest(attempts);

        using (var notFound = await sut.SendAsync(request))
        {
            Assert.Equal((int)HttpStatusCode.NotFound, notFound.StatusCode);
        }

        await Assert.ThrowsAsync<HttpRequestException>(() => sut.SendAsync(request));
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(attempts.Attempts[^1].RetryScheduled);
    }

    public static IEnumerable<object[]> NonRetryableTlsFailures()
    {
        yield return [new HttpRequestException(HttpRequestError.SecureConnectionError,
            "private", new AuthenticationException("private"))];
        yield return [new HttpRequestException(HttpRequestError.SecureConnectionError, "private")];
    }

    private static UpstreamRequest CreateRequest(
        UpstreamAttemptCollector attempts,
        bool enabled = true,
        ProviderKind kind = ProviderKind.OpenAiCompatibleApiKey,
        string baseUrl = "https://provider.example/v1")
        => new(
            new Uri(baseUrl.TrimEnd('/') + "/responses"),
            "test-key",
            """{"model":"deepseek-v4.1-flash","input":"hello","stream":true}""",
            true,
            new Dictionary<string, string> { ["X-Test-Header"] = "unchanged" },
            ExecutionContext: new UpstreamExecutionContext(
                kind,
                baseUrl,
                "deepseek-v4.1-flash",
                UpstreamProtocol.Responses,
                AllowRetry: true,
                AttemptCollector: attempts,
                AllowDirectResponsesTlsRetry: enabled));

    private static HttpRequestException TlsReset()
        => new(
            HttpRequestError.SecureConnectionError,
            "private",
            new IOException("private", new SocketException((int)SocketError.ConnectionReset)));

    private static HttpResponseMessage JsonResponse(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        };

    private sealed class SequencedHandler(params Func<HttpResponseMessage>[] actions) : HttpMessageHandler
    {
        private int _index;
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(
                await request.Content!.ReadAsStringAsync(cancellationToken),
                request.Headers.Authorization?.ToString(),
                request.Content.Headers.ContentType?.ToString(),
                request.Headers.Accept.ToString()));
            var action = actions[Math.Min(_index++, actions.Length - 1)];
            return await Task.FromResult(action());
        }
    }

    private sealed record CapturedRequest(string Body, string? Authorization, string? ContentType, string Accept);
}
