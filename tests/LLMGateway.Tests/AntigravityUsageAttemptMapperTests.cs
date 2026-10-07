using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class AntigravityUsageAttemptMapperTests
{
    [Fact]
    public void Map_expands_transport_attempts_and_assigns_tokens_only_to_final_winner()
    {
        var attempts = AntigravityUsageAttemptMapper.Map(
            "provider", "model", "gemini", StatusCodes.Status200OK, wasCancelled: false,
            new UsageTokens(10, null, null, 5, null, 15), 120, 500,
            new ProviderModelPricing(1m, null, null, 2m, "CNY"),
            [
                new UpstreamTransportAttempt(1, 0, 20, "ResponseEnded"),
                new UpstreamTransportAttempt(2, StatusCodes.Status200OK, 400)
            ]);

        Assert.Equal(2, attempts.Count);
        Assert.Equal(StatusCodes.Status502BadGateway, attempts[0].StatusCode);
        Assert.False(attempts[0].IsWinner);
        Assert.Equal(UsageTokens.Unknown, attempts[0].Tokens);
        Assert.Equal(StatusCodes.Status200OK, attempts[1].StatusCode);
        Assert.True(attempts[1].IsWinner);
        Assert.Equal(15, attempts[1].Tokens.TotalTokens);
        Assert.Equal(120, attempts[1].TimeToFirstMeaningfulOutputMilliseconds);
    }

    [Fact]
    public void Map_uses_fallback_attempt_when_no_transport_send_was_captured()
    {
        var attempts = AntigravityUsageAttemptMapper.Map(
            "provider", "model", "gemini", StatusCodes.Status503ServiceUnavailable, wasCancelled: false,
            UsageTokens.Unknown, null, 3, null, []);

        var attempt = Assert.Single(attempts);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, attempt.StatusCode);
        Assert.False(attempt.IsWinner);
    }
}
