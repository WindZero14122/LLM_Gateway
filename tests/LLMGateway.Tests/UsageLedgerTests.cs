using LLMGateway.Core.Usage;

namespace LLMGateway.Tests;

public sealed class UsageLedgerTests
{
    [Fact]
    public void Parser_extracts_cache_and_reasoning_usage_without_retaining_output()
    {
        var tokens = OpenAiUsageParser.Parse("""
            {"usage":{"prompt_tokens":100,"completion_tokens":25,"total_tokens":125,
            "prompt_tokens_details":{"cached_tokens":80},
            "completion_tokens_details":{"reasoning_tokens":7}}}
            """);

        Assert.Equal(100, tokens.InputTokens);
        Assert.Equal(80, tokens.CachedReadTokens);
        Assert.Equal(25, tokens.OutputTokens);
        Assert.Equal(7, tokens.ReasoningTokens);
        Assert.Equal(0.8m, tokens.CacheHitRate);
    }

    [Fact]
    public void Parser_reads_responses_usage_details_and_keeps_zero_as_known()
    {
        var tokens = OpenAiUsageParser.Parse("""
            {"usage":{"input_tokens":0,"output_tokens":0,"total_tokens":0,
            "input_tokens_details":{"cached_tokens":0},
            "output_tokens_details":{"reasoning_tokens":0}}}
            """);

        Assert.Equal(0, tokens.InputTokens);
        Assert.Equal(0, tokens.CachedReadTokens);
        Assert.Equal(0, tokens.OutputTokens);
        Assert.Equal(0, tokens.ReasoningTokens);
        Assert.Equal(0, tokens.TotalTokens);
    }

    [Fact]
    public void Parser_supports_responses_detail_names_alongside_chat_compatibility()
    {
        var tokens = OpenAiUsageParser.Parse("""
            {"usage":{"input_tokens":100,"output_tokens":25,"total_tokens":125,
            "input_tokens_details":{"cached_tokens":80},
            "output_tokens_details":{"reasoning_tokens":7}}}
            """);

        Assert.Equal(100, tokens.InputTokens);
        Assert.Equal(80, tokens.CachedReadTokens);
        Assert.Equal(25, tokens.OutputTokens);
        Assert.Equal(7, tokens.ReasoningTokens);
        Assert.Equal(125, tokens.TotalTokens);
    }

    [Fact]
    public void Parser_treats_valid_non_object_json_as_unknown()
    {
        Assert.Equal(UsageTokens.Unknown, OpenAiUsageParser.Parse("[]"));
        Assert.Equal(UsageTokens.Unknown, OpenAiUsageParser.Parse("\"not-an-object\""));
    }

    [Fact]
    public async Task Summary_sums_known_token_totals_and_includes_losing_race_attempts()
    {
        var ledger = new InMemoryUsageLedger();
        var now = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(new UsageRecord(
            "request-1", now, "auto-fast", true, 200, 900,
            [
                new UsageAttempt("slow", "slow-model", "slow", 499, false, true, UsageTokens.Unknown, null, 500),
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false, new UsageTokens(50, 40, null, 10, null, 60), 180, 800)
            ]));

        var summary = await ledger.GetSummaryAsync(providerId: "fast");

        Assert.Equal(1, summary.RequestCount);
        Assert.Equal(2, (await ledger.GetSummaryAsync()).AttemptCount);
        Assert.Equal(50, summary.InputTokens);
        // 部分 attempt 未上报 token（如取消的慢候选）不拖垮整体统计：已知部分正常求和。
        Assert.Equal(50, (await ledger.GetSummaryAsync()).InputTokens);
        Assert.Equal(180d, summary.AverageTimeToFirstMeaningfulOutputMilliseconds);
    }

    [Fact]
    public async Task Group_provider_filter_uses_only_the_selected_attempts()
    {
        var ledger = new InMemoryUsageLedger();
        await ledger.RecordAsync(new UsageRecord(
            "request-1",
            DateTimeOffset.UtcNow,
            "auto-fast",
            false,
            200,
            500,
            [
                new UsageAttempt("slow", "slow-model", "slow", 200, false, false,
                    new UsageTokens(7, null, null, 3, null, 10), 300, 400),
                new UsageAttempt("fast", "fast-model", "fast", 200, true, false,
                    new UsageTokens(70, null, null, 30, null, 100), 100, 200)
            ]));

        var groups = await ledger.GetGroupsAsync(UsageGroupBy.Provider, providerId: "slow");

        var group = Assert.Single(groups);
        Assert.Equal("slow", group.Key);
        Assert.Equal(1, group.Summary.AttemptCount);
        Assert.Equal(7, group.Summary.InputTokens);
        Assert.Equal(300d, group.Summary.AverageTimeToFirstMeaningfulOutputMilliseconds);
    }

    [Fact]
    public void Summary_converts_usd_and_cny_costs_to_cny_before_adding()
    {
        var record = new UsageRecord(
            "request-1",
            DateTimeOffset.UtcNow,
            "auto-fast",
            false,
            200,
            500,
            [
                new UsageAttempt("usd", "usd-model", "usd", 200, true, false, UsageTokens.Unknown, null, 100,
                    1m, new UsagePriceSnapshot(null, null, null, null, "USD")),
                new UsageAttempt("cny", "cny-model", "cny", 200, false, false, UsageTokens.Unknown, null, 100,
                    2m, new UsagePriceSnapshot(null, null, null, null, "CNY"))
            ]);

        var summary = UsageAggregator.Summarize([record]);

        Assert.Equal(8.8m, summary.EstimatedCost);
        Assert.Equal("CNY", summary.CostCurrency);
    }

    [Fact]
    public void Summary_keeps_unknown_currency_unknown()
    {
        var record = new UsageRecord(
            "request-1", DateTimeOffset.UtcNow, "model", false, 200, 500,
            [new UsageAttempt("provider", "model", "model", 200, true, false, UsageTokens.Unknown, null, 100,
                1m, new UsagePriceSnapshot(null, null, null, null, "EUR"))]);

        Assert.Null(UsageAggregator.Summarize([record]).EstimatedCost);
    }

    [Fact]
    public void Cache_savings_from_usd_prices_are_reported_in_cny()
    {
        var record = new UsageRecord(
            "request-1", DateTimeOffset.UtcNow, "model", false, 200, 500,
            [new UsageAttempt("provider", "model", "model", 200, true, false,
                new UsageTokens(100, 100, null, 10, null, 110), null, 100,
                1m, new UsagePriceSnapshot(1m, 0.2m, null, null, "USD"))]);

        Assert.Equal(0.000544m, UsageAggregator.Summarize([record]).CacheSavings);
    }

    [Fact]
    public void Cache_savings_skip_attempts_without_price_snapshot()
    {
        var record = new UsageRecord(
            "request-1", DateTimeOffset.UtcNow, "model", false, 200, 500,
            [
                // Priced before the user marked model prices: no snapshot.
                new UsageAttempt("provider", "model", "model", 200, true, false,
                    new UsageTokens(100, 100, null, 10, null, 110), null, 100,
                    null, null),
                // Priced afterwards: contributes its own savings.
                new UsageAttempt("provider", "model", "model", 200, true, false,
                    new UsageTokens(100, 50, null, 10, null, 110), null, 100,
                    0.1m, new UsagePriceSnapshot(1m, 0.2m, null, null, "CNY"))
            ]);

        // (1 - 0.2) * 50 / 1_000_000, unpriced attempt skipped instead of voiding the sum.
        Assert.Equal(0.00004m, UsageAggregator.Summarize([record]).CacheSavings);
    }

    [Fact]
    public void Cache_savings_stay_unknown_when_no_attempt_is_priced()
    {
        var record = new UsageRecord(
            "request-1", DateTimeOffset.UtcNow, "model", false, 200, 500,
            [new UsageAttempt("provider", "model", "model", 200, true, false,
                new UsageTokens(100, 100, null, 10, null, 110), null, 100,
                null, null)]);

        Assert.Null(UsageAggregator.Summarize([record]).CacheSavings);
    }
}
