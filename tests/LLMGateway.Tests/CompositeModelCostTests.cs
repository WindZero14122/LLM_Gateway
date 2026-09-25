using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CompositeModelCostTests
{
    [Fact]
    public void Calculates_default_96_percent_cache_mix_in_cny_per_hundred_million_tokens()
    {
        var pricing = new ProviderModelPricing(
            InputPerMillionTokens: 1m,
            CachedReadPerMillionTokens: 0.1m,
            CacheWritePerMillionTokens: null,
            OutputPerMillionTokens: 2m,
            Currency: "CNY");

        var result = CompositeModelCost.CalculateCnyPerHundredMillionTokens(pricing);

        Assert.Equal(14.025554928m, result);
    }

    [Fact]
    public void Converts_usd_price_to_cny_before_displaying_hundred_million_token_cost()
    {
        var pricing = new ProviderModelPricing(
            InputPerMillionTokens: 0.2m,
            CachedReadPerMillionTokens: 0.02m,
            CacheWritePerMillionTokens: null,
            OutputPerMillionTokens: 1.2m,
            Currency: "USD");

        var result = CompositeModelCost.CalculateCnyPerHundredMillionTokens(pricing);

        Assert.Equal(20.31671758208m, result);
    }

    [Theory]
    [InlineData(null, 0.1, 2d, "CNY")]
    [InlineData(1d, null, 2d, "CNY")]
    [InlineData(1d, 0.1, null, "CNY")]
    [InlineData(1d, 0.1, 2d, null)]
    [InlineData(1d, 0.1, 2d, "EUR")]
    public void Returns_unknown_when_required_price_or_supported_currency_is_missing(
        double? input,
        double? cachedRead,
        double? output,
        string? currency)
    {
        var pricing = new ProviderModelPricing(
            input is null ? null : (decimal)input.Value,
            cachedRead is null ? null : (decimal)cachedRead.Value,
            null,
            output is null ? null : (decimal)output.Value,
            currency);

        Assert.Null(CompositeModelCost.CalculateCnyPerHundredMillionTokens(pricing));
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    public void Rejects_cache_hit_rates_outside_zero_to_one(double cacheHitRate)
    {
        var pricing = new ProviderModelPricing(1m, 0.1m, null, 2m, "CNY");

        Assert.Null(CompositeModelCost.CalculateCnyPerHundredMillionTokens(pricing, (decimal)cacheHitRate));
    }
}
