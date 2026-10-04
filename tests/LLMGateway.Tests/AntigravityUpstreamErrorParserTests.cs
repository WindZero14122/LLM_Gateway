using System.Net;
using System.Net.Http.Headers;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Tests;

public sealed class AntigravityUpstreamErrorParserTests
{
    [Fact]
    public void Parse_ReadsRetryInfoAndKeepsOnlySafeClassification()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        var info = AntigravityUpstreamErrorParser.Parse(response, """
            {"error":{"status":"RESOURCE_EXHAUSTED","message":"private account detail","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"2.500s"}]}}
            """);

        Assert.Equal(AntigravityFailureKind.RateLimited, info.Kind);
        Assert.Equal(429, info.StatusCode);
        Assert.Equal("RESOURCE_EXHAUSTED", info.UpstreamStatus);
        Assert.Equal(2.5, info.RetryAfter!.Value.TotalSeconds, 3);
        Assert.False(info.HasQuotaFailure);
    }

    [Fact]
    public void Parse_QuotaFailureWithoutExplicitExhaustionDoesNotBecomePermanent()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        var info = AntigravityUpstreamErrorParser.Parse(response, """
            {"error":{"status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.QuotaFailure","violations":[{"quotaMetric":"requests"}]}]}}
            """);

        Assert.Equal(AntigravityFailureKind.RateLimited, info.Kind);
        Assert.True(info.HasQuotaFailure);
        Assert.Null(info.RetryAfter);
    }

    [Fact]
    public void Parse_ExplicitQuotaExhaustionBlocksTransientRetryClassification()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        var info = AntigravityUpstreamErrorParser.Parse(response, """
            {"error":{"status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.QuotaExhausted"},{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"1s"}]}}
            """);

        Assert.Equal(AntigravityFailureKind.QuotaExhausted, info.Kind);
        Assert.False(info.IsRetryableRateLimit);
        Assert.Equal(TimeSpan.FromSeconds(1), info.RetryAfter);
    }

    [Fact]
    public void Parse_UsesTheLongestHeaderOrBodyRetryDelay()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
        var info = AntigravityUpstreamErrorParser.Parse(response, """
            {"error":{"status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"2s"}]}}
            """);

        Assert.Equal(TimeSpan.FromSeconds(5), info.RetryAfter);
    }
}
