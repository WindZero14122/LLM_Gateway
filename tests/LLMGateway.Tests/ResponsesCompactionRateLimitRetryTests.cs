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
    [InlineData(true, 0, false, 3, true)]
    [InlineData(true, 11, false, 1, true)]
    public async Task PersistentRateLimitPreservesFinalResponseAndBoundsAttempts(
        bool enabled, int retryAfterSeconds, bool useDate, int expectedSends, bool inference = false)
    {
        using var handler = new RateLimitedHandler(retryAfterSeconds, useDate, inference);
        using var http = new HttpClient(handler);
        var attempts = new UpstreamAttemptCollector();

        using var result = await new OpenAiCompatibleUpstreamClient(http).SendAsync(CreateRequest(attempts, enabled, inference));

        Assert.Equal(429, result.StatusCode);
        Assert.Equal(handler.ErrorBody, await result.Content.ReadAsStringAsync());
        Assert.NotNull(result.Message.Headers.RetryAfter);
        Assert.Equal(expectedSends, handler.Sends);
        Assert.Equal(Enumerable.Range(1, expectedSends), attempts.Attempts.Select(a => a.AttemptIndex));
        Assert.All(attempts.Attempts.Take(expectedSends - 1), a => Assert.Equal(RetryReason(inference), a.FailureReason));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringRetryAfterPreventsAnotherSend(bool inference)
    {
        using var handler = new RateLimitedHandler(6, false, inference);
        using var http = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var attempts = new UpstreamAttemptCollector();
        var send = new OpenAiCompatibleUpstreamClient(http).SendAsync(CreateRequest(attempts, true, inference), cancellation.Token);

        Assert.Equal(RetryReason(inference), Assert.Single(attempts.Attempts).FailureReason);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.Equal(1, handler.Sends);
    }

    private static string RetryReason(bool inference)
        => inference ? "inference_rate_limit_retry" : "compaction_rate_limit_retry";

    private static UpstreamRequest CreateRequest(UpstreamAttemptCollector attempts, bool enabled, bool inference)
        => new(new Uri("https://provider.example/v1/responses"), "test-key", "{}", false,
            ExecutionContext: new UpstreamExecutionContext(ProviderKind.OpenAiCompatibleApiKey,
                "https://provider.example/v1", Protocol: UpstreamProtocol.Responses,
                AttemptCollector: attempts, AllowCompactionRateLimitRetry: enabled && !inference,
                AllowInferenceRateLimitRetry: enabled && inference));

    private sealed class RateLimitedHandler(int retryAfterSeconds, bool useDate, bool inference) : HttpMessageHandler
    {
        public int Sends { get; private set; }
        public string ErrorBody => inference ? "{\"error\":{\"code\":\"concurrency_limit_exceeded\"}}" : "rate limited";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(ErrorBody)
            };
            response.Headers.RetryAfter = useDate
                ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(retryAfterSeconds + 1))
                : new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
            return Task.FromResult(response);
        }
    }
}
