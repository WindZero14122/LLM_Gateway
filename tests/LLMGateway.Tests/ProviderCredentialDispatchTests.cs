using System.Net;
using LLMGateway.Core;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class ProviderCredentialDispatchTests
{
    [Fact]
    public async Task Confirmed_401_switches_once_to_another_key_and_records_each_key_id()
    {
        using var handler = new SequencedHandler(HttpStatusCode.Unauthorized, HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();
        var requestBody = """{"model":"m","messages":[{"role":"user","content":"hello"}]}""";
        var request = CreateRequest(requestBody, attempts);

        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(request);

        Assert.Equal((int)HttpStatusCode.OK, response.StatusCode);
        Assert.Collection(handler.AuthorizationValues,
            value => Assert.Equal("Bearer key-a", value),
            value => Assert.Equal("Bearer key-b", value));
        Assert.All(handler.Bodies, body => Assert.Equal(requestBody, body));
        Assert.Collection(attempts.Attempts,
            attempt =>
            {
                Assert.Equal("key-a", attempt.ProviderCredentialId);
                Assert.Equal("provider_key_auth_rejected", attempt.FailureReason);
                Assert.True(attempt.RetryScheduled);
            },
            attempt =>
            {
                Assert.Equal("key-b", attempt.ProviderCredentialId);
                Assert.Equal(200, attempt.StatusCode);
            });
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Forbidden_and_429_never_switch_credentials(HttpStatusCode status)
    {
        using var handler = new SequencedHandler(status);
        using var client = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();
        var request = CreateRequest("{}", attempts);

        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(request);

        Assert.Equal((int)status, response.StatusCode);
        Assert.Equal(["Bearer key-a"], handler.AuthorizationValues);
        Assert.Equal("key-a", Assert.Single(attempts.Attempts).ProviderCredentialId);
    }

    [Fact]
    public async Task Authentication_failover_is_limited_to_one_alternative_key()
    {
        using var handler = new SequencedHandler(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();
        var request = CreateRequest("{}", attempts);

        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(request);

        Assert.Equal((int)HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(["Bearer key-a", "Bearer key-b"], handler.AuthorizationValues);
        Assert.Equal(2, attempts.Attempts.Count);
    }

    [Fact]
    public async Task Confirmed_401_can_switch_after_same_key_responses_rate_limit_retries()
    {
        using var handler = new SequencedHandler(
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();
        var request = new UpstreamRequest(
            new Uri("https://provider.example/v1/responses"),
            "key-a",
            """{"model":"m","input":"hello"}""",
            IsStreaming: false,
            ExecutionContext: new UpstreamExecutionContext(
                ProviderKind.OpenAiCompatibleApiKey,
                "https://provider.example/v1",
                "m",
                UpstreamProtocol.Responses,
                AllowRetry: true,
                AttemptCollector: attempts,
                AllowInferenceRateLimitRetry: true,
                ProviderCredentialId: "key-a",
                AuthenticationFailoverResolver: _ => new UpstreamCredential("key-b", "key-b")));

        using var response = await new OpenAiCompatibleUpstreamClient(client).SendAsync(request);

        Assert.Equal((int)HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["Bearer key-a", "Bearer key-a", "Bearer key-a", "Bearer key-b"], handler.AuthorizationValues);
        Assert.Equal(["key-a", "key-a", "key-a", "key-b"], attempts.Attempts.Select(static attempt => attempt.ProviderCredentialId));
        Assert.Equal("provider_key_auth_rejected", attempts.Attempts[2].FailureReason);
    }

    [Fact]
    public async Task Transport_failure_does_not_switch_credentials()
    {
        var handler = new ThrowingHandler();
        using var client = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();
        var request = CreateRequest("{}", attempts);

        await Assert.ThrowsAsync<HttpRequestException>(() => new OpenAiCompatibleUpstreamClient(client).SendAsync(request));

        Assert.Equal(["Bearer key-a"], handler.AuthorizationValues);
        Assert.Equal("key-a", Assert.Single(attempts.Attempts).ProviderCredentialId);
    }

    private static UpstreamRequest CreateRequest(
        string body,
        UpstreamAttemptCollector attempts)
        => new(
            new Uri("https://provider.example/v1/chat/completions"),
            "key-a",
            body,
            IsStreaming: false,
            ExecutionContext: new UpstreamExecutionContext(
                ProviderKind.OpenAiCompatibleApiKey,
                "https://provider.example/v1",
                "m",
                UpstreamProtocol.ChatCompletions,
                AllowRetry: true,
                AttemptCollector: attempts,
                ProviderCredentialId: "key-a",
                AuthenticationFailoverResolver: _ => new UpstreamCredential("key-b", "key-b")));

    private sealed class SequencedHandler(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private int _index;
        public List<string?> AuthorizationValues { get; } = [];
        public List<string?> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AuthorizationValues.Add(request.Headers.Authorization?.ToString());
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var status = statuses[Math.Min(_index++, statuses.Length - 1)];
            var content = status == HttpStatusCode.TooManyRequests
                ? "{\"error\":{\"code\":\"rate_limit_exceeded\",\"type\":\"rate_limit_error\"}}"
                : "{}";
            return new HttpResponseMessage(status) { Content = new StringContent(content) };
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        public List<string?> AuthorizationValues { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AuthorizationValues.Add(request.Headers.Authorization?.ToString());
            throw new HttpRequestException("simulated transport failure");
        }
    }
}
