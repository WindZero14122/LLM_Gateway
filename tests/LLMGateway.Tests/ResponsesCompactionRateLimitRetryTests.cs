using System.Net;
using System.Net.Http.Headers;
using LLMGateway.Core;
using LLMGateway.Providers;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ResponsesCompactionRateLimitRetryTests
{
    [Theory]
    [InlineData(false, 0, false, 1)]
    [InlineData(true, 11, false, 1)]
    [InlineData(true, 11, true, 1)]
    [InlineData(true, 0, false, 3)]
    public async Task PersistentRateLimitPreservesFinalResponseAndBoundsAttempts(
        bool enabled, int retryAfterSeconds, bool useDate, int expectedSends)
    {
        using var handler = new RateLimitedHandler(retryAfterSeconds, useDate);
        using var http = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();

        using var result = await new OpenAiCompatibleUpstreamClient(http).SendAsync(CreateRequest(attempts, enabled));

        Assert.Equal(429, result.StatusCode);
        Assert.Equal("rate limited", await result.Content.ReadAsStringAsync());
        Assert.NotNull(result.Message.Headers.RetryAfter);
        Assert.Equal(expectedSends, handler.Sends);
        Assert.Equal(Enumerable.Range(1, expectedSends), attempts.Attempts.Select(a => a.AttemptIndex));
        Assert.All(attempts.Attempts.Take(expectedSends - 1), a => Assert.Equal("compaction_rate_limit_retry", a.FailureReason));
    }

    [Fact]
    public async Task CancellationDuringRetryAfterPreventsAnotherSend()
    {
        using var handler = new RateLimitedHandler(6, false);
        using var http = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var attempts = new UpstreamAttemptCollector();
        var send = new OpenAiCompatibleUpstreamClient(http).SendAsync(CreateRequest(attempts, true), cancellation.Token);

        Assert.Equal("compaction_rate_limit_retry", Assert.Single(attempts.Attempts).FailureReason);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.Equal(1, handler.Sends);
    }

    private static UpstreamRequest CreateRequest(UpstreamAttemptCollector attempts, bool enabled)
        => new(new Uri("https://provider.example/v1/responses"), "test-key", "{}", false,
            ExecutionContext: new UpstreamExecutionContext(ProviderKind.OpenAiCompatibleApiKey,
                "https://provider.example/v1", Protocol: UpstreamProtocol.Responses,
                AttemptCollector: attempts, AllowCompactionRateLimitRetry: enabled));

    private sealed class RateLimitedHandler(int retryAfterSeconds, bool useDate) : HttpMessageHandler
    {
        public int Sends { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("rate limited")
            };
            response.Headers.RetryAfter = useDate
                ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(retryAfterSeconds + 1))
                : new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
            return Task.FromResult(response);
        }
    }
}
