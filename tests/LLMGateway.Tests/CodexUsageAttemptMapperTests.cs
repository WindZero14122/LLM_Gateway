using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class CodexUsageAttemptMapperTests
{
    [Fact]
    public void Service_tier_facts_preserve_accounting_and_are_separate_on_retries()
    {
        var first = new UsageAttempt("p", "m", "upstream", 502, false, false, UsageTokens.Unknown, null, 35);
        var final = new UsageAttempt("p", "m", "upstream", 200, true, false, UsageTokens.Unknown, null, 99,
            EstimatedCost: 0m, CostSource: "gateway-codex-auto-review-zero");
        var attempts = CodexUsageAttemptMapper.ApplyObservedServiceTiers([first, final], "priority", "default");
        Assert.Equal(first with { RequestedServiceTier = "priority" }, attempts[0]);
        Assert.Equal(final with { RequestedServiceTier = "priority", ReportedServiceTier = "default" }, attempts[1]);
        Assert.Null(CodexUsageAttemptMapper.ApplyObservedServiceTiers([first], "priority", "default")[0].ReportedServiceTier);
    }

    [Fact]
    public void Map_expands_transport_attempts_and_assigns_tokens_only_to_final_winner()
    {
        var attempts = CodexUsageAttemptMapper.Map(
            "provider", "model", "gpt-6.1-sol", StatusCodes.Status200OK, wasCancelled: false,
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
        Assert.Equal(20, attempts[0].DurationMilliseconds);
        Assert.Equal(480, attempts[1].DurationMilliseconds);
    }

    [Fact]
    public void Map_uses_end_to_end_duration_on_final_attempt_so_speed_metrics_are_not_dropped()
    {
        var attempts = CodexUsageAttemptMapper.Map(
            "basalt", "basalt-model", "qwen4", StatusCodes.Status200OK, wasCancelled: false,
            new UsageTokens(10, null, null, 200, null, 210),
            timeToFirstMeaningfulOutputMilliseconds: 120,
            durationMilliseconds: 2_120,
            pricing: null,
            transportAttempts: [new UpstreamTransportAttempt(1, StatusCodes.Status200OK, 5)]);

        var attempt = Assert.Single(attempts);
        Assert.Equal(2_120, attempt.DurationMilliseconds);

        var snapshot = UsagePerformanceAggregator.Aggregate(
        [
            new UsageRecord(
                "req-1",
                DateTimeOffset.UtcNow,
                "basalt/qwen4",
                IsStreaming: true,
                StatusCodes.Status200OK,
                2_120,
                attempts,
                LogicalRequestStatus.Succeeded)
        ]);

        var metrics = snapshot.ByProviderId["basalt"];
        Assert.Equal(1, metrics.TimeToFirstTokenSampleCount);
        Assert.Equal(120, metrics.AverageTimeToFirstTokenMilliseconds);
        Assert.Equal(1, metrics.OutputTokenSpeedSampleCount);
        Assert.Equal(100, metrics.AverageOutputTokensPerSecond);
    }

    [Fact]
    public void Map_uses_fallback_attempt_when_no_transport_send_was_captured()
    {
        var attempts = CodexUsageAttemptMapper.Map(
            "provider", "model", "gpt-6.1-sol", StatusCodes.Status503ServiceUnavailable, wasCancelled: false,
            UsageTokens.Unknown, null, 3, null, []);

        var attempt = Assert.Single(attempts);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, attempt.StatusCode);
        Assert.False(attempt.IsWinner);
    }

    [Fact]
    public void Verified_internal_review_preserves_tokens_and_records_a_known_local_zero()
    {
        var sent = new CodexExecutionCapture { HasAuthenticatedAutoReviewRoute = true, UpstreamRequestSent = true };
        var original = new UsageAttempt("oauth", "hidden", CodexInternalModels.AutoReview, 200, true, false,
            new UsageTokens(10, 3, null, 5, null, 15), 120, 500,
            EstimatedCost: 4m, OAuthAccountScopeKey: "scope");
        var attempt = Assert.Single(CodexUsageAttemptMapper.ApplyVerifiedAutoReviewLocalAccounting(
            ProviderKind.CodexOAuth, sent, [original]));
        Assert.Equal(0m, attempt.EstimatedCost);
        Assert.Equal(0m, UsageCostConversion.SumToReportingCny([attempt]));
        Assert.Equal(original.Tokens, attempt.Tokens);
        Assert.Equal(original.OAuthAccountScopeKey, attempt.OAuthAccountScopeKey);
        Assert.Equal("gateway-codex-auto-review-zero", attempt.CostSource);
        Assert.Equal(4m, original.EstimatedCost);
    }

    [Fact]
    public void Review_accounting_rejects_unverified_or_nonexact_attempts()
    {
        var sent = new CodexExecutionCapture { HasAuthenticatedAutoReviewRoute = true, UpstreamRequestSent = true };
        var ordinary = new CodexExecutionCapture { IsAutoReviewRequest = true, UpstreamRequestSent = true };
        var review = new UsageAttempt("oauth", "hidden", CodexInternalModels.AutoReview, 200, true, false,
            UsageTokens.Unknown, null, 500, OAuthAccountScopeKey: "scope");
        Assert.Equal(review, Assert.Single(CodexUsageAttemptMapper.ApplyVerifiedAutoReviewLocalAccounting(
            ProviderKind.CodexOAuth, ordinary, [review])));
        Assert.Equal(review, Assert.Single(CodexUsageAttemptMapper.ApplyVerifiedAutoReviewLocalAccounting(
            ProviderKind.AcpAgent, sent, [review])));
        var alias = review with { UpstreamModelId = "alias" };
        var unscoped = review with { OAuthAccountScopeKey = null };
        Assert.Equal(new[] { alias, unscoped }, CodexUsageAttemptMapper.ApplyVerifiedAutoReviewLocalAccounting(
            ProviderKind.CodexOAuth, sent, [alias, unscoped]));
    }
}
