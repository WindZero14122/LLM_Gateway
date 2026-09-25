using LLMGateway.Core;
using LLMGateway.Core.Usage;

namespace LLMGateway.Tests;

public sealed class CostCalculatorTests
{
    [Fact]
    public void Calculates_cost_from_all_prices_and_tokens()
    {
        var pricing = new ProviderModelPricing(
            InputPerMillionTokens: 5.00m,
            CachedReadPerMillionTokens: 0.50m,
            CacheWritePerMillionTokens: 2.00m,
            OutputPerMillionTokens: 15.00m,
            Currency: "USD");
        var tokens = new UsageTokens(
            InputTokens: 1_000_000,
            CachedReadTokens: 100_000,
            CacheWriteTokens: 50_000,
            OutputTokens: 200_000,
            ReasoningTokens: 50_000,
            TotalTokens: 1_350_000);

        var cost = CostCalculator.Calculate(tokens, pricing);

        Assert.NotNull(cost);
        // prompt_tokens 是总输入：普通输入只剩 850K，缓存读/写分别按各自价格计费。
        Assert.Equal(4.25m + 0.05m + 0.10m + 3.00m, cost.CalculatedCost);
        Assert.Equal("USD", cost.Currency);
        Assert.Equal("configured", cost.CostSource);
    }

    [Fact]
    public void Does_not_charge_cached_tokens_again_at_input_price()
    {
        var pricing = new ProviderModelPricing(1.00m, 0.10m, null, null, "CNY");
        var tokens = new UsageTokens(
            InputTokens: 1_000_000,
            CachedReadTokens: 900_000,
            CacheWriteTokens: null,
            OutputTokens: null,
            ReasoningTokens: null,
            TotalTokens: 1_000_000);

        var cost = CostCalculator.Calculate(tokens, pricing);

        Assert.NotNull(cost);
        // 100K ordinary tokens at 1.00 CNY/million plus 900K cached tokens
        // at 0.10 CNY/million.
        Assert.Equal(0.10m + 0.09m, cost.CalculatedCost);
    }

    [Fact]
    public void Returns_null_when_no_pricing_is_configured()
    {
        var cost = CostCalculator.Calculate(
            new UsageTokens(100, null, null, 10, null, 110),
            pricing: null);

        Assert.Null(cost);
    }

    [Fact]
    public void Returns_null_when_all_prices_are_null()
    {
        var pricing = ProviderModelPricing.None;
        var cost = CostCalculator.Calculate(
            new UsageTokens(100, null, null, 10, null, 110),
            pricing);

        Assert.Null(cost);
    }

    [Fact]
    public void Skips_priced_dimensions_with_unknown_tokens()
    {
        var pricing = new ProviderModelPricing(1.00m, null, null, 2.00m, "USD");
        var tokens = new UsageTokens(
            InputTokens: 100,
            CachedReadTokens: null,
            CacheWriteTokens: null,
            OutputTokens: null,
            ReasoningTokens: null,
            TotalTokens: 100);

        var cost = CostCalculator.Calculate(tokens, pricing);

        // Output is priced but its token count is unknown: the priced-input
        // part is still a useful lower bound, so cost is partial, not null.
        Assert.NotNull(cost);
        Assert.Equal(100m * 1.00m / 1_000_000m, cost.CalculatedCost);
    }

    [Fact]
    public void Ignores_cache_write_price_when_upstream_never_reports_it()
    {
        // OpenAI-style usage never carries cache write tokens; a configured
        // cache-write price must not void the whole request cost.
        var pricing = new ProviderModelPricing(5.00m, null, 2.00m, 15.00m, "USD");
        var tokens = new UsageTokens(1_000_000, null, null, 200_000, null, 1_200_000);

        var cost = CostCalculator.Calculate(tokens, pricing);

        Assert.NotNull(cost);
        Assert.Equal(5.00m + 3.00m, cost.CalculatedCost);
    }

    [Fact]
    public void Returns_null_when_every_priced_dimension_lacks_tokens()
    {
        var pricing = new ProviderModelPricing(1.00m, null, null, 2.00m, "USD");
        var cost = CostCalculator.Calculate(UsageTokens.Unknown, pricing);

        Assert.Null(cost);
    }

    [Fact]
    public void Rounds_cost_to_six_decimal_places()
    {
        var pricing = new ProviderModelPricing(InputPerMillionTokens: 0.000001m, null, null, null, "USD");
        var tokens = new UsageTokens(500_000, null, null, null, null, 500_000);

        var cost = CostCalculator.Calculate(tokens, pricing);

        Assert.NotNull(cost);
        Assert.Equal(0.000001m, cost.CalculatedCost);
    }

    [Fact]
    public void Converts_usd_cost_to_cny_for_reporting()
    {
        var pricing = new ProviderModelPricing(1m, null, null, null, "USD");
        var tokens = new UsageTokens(1_000_000, null, null, null, null, 1_000_000);

        var cost = CostCalculator.Calculate(tokens, pricing);

        Assert.NotNull(cost);
        Assert.Equal(1m, cost.CalculatedCost);
        Assert.Equal(6.8m, UsageCostConversion.ToReportingCny(cost.CalculatedCost, cost.Currency));
    }

    [Theory]
    [InlineData("CNY")]
    [InlineData("RMB")]
    public void Treats_cny_and_rmb_as_the_same_reporting_currency(string currency)
    {
        Assert.True(CurrencyExchangeRates.TryConvertToCny(2m, currency, out var converted));
        Assert.Equal(2m, converted);
    }

    [Fact]
    public void Does_not_guess_unknown_currency()
    {
        Assert.False(CurrencyExchangeRates.TryConvertToCny(2m, "EUR", out _));
        Assert.Null(UsageCostConversion.ToReportingCny(2m, null));
    }

    [Fact]
    public void Currency_is_null_when_not_configured()
    {
        var pricing = new ProviderModelPricing(1.00m, null, null, 2.00m, null);
        var cost = CostCalculator.Calculate(
            new UsageTokens(100, null, null, 10, null, 110),
            pricing);

        Assert.NotNull(cost);
        Assert.Null(cost.Currency);
        Assert.Equal("configured", cost.CostSource);
    }
}
