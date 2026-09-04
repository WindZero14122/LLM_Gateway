namespace LLMGateway.Core;

/// <summary>
/// Calculates a representative blended model cost from the observed input/output
/// token mix and an assumed prompt-cache hit rate. Configured prices are per one
/// million tokens; the public result is reported in CNY per one hundred million tokens.
/// </summary>
public static class CompositeModelCost
{
    public const decimal InputTokenShare = 0.99771698m;
    public const decimal OutputTokenShare = 0.00228302m;
    public const decimal DefaultCacheHitRate = 0.96m;
    public const decimal MillionsPerHundredMillionTokens = 100m;

    /// <summary>
    /// C = Ri[(1-H)Pi + HPc] + RoPo, converted to CNY and scaled from
    /// one million to one hundred million tokens.
    /// </summary>
    public static decimal? CalculateCnyPerHundredMillionTokens(
        ProviderModelPricing? pricing,
        decimal cacheHitRate = DefaultCacheHitRate)
    {
        if (pricing?.InputPerMillionTokens is not { } inputPrice ||
            pricing.CachedReadPerMillionTokens is not { } cachedReadPrice ||
            pricing.OutputPerMillionTokens is not { } outputPrice ||
            cacheHitRate is < 0m or > 1m)
        {
            return null;
        }

        var nativePerMillion =
            InputTokenShare * ((1m - cacheHitRate) * inputPrice + cacheHitRate * cachedReadPrice) +
            OutputTokenShare * outputPrice;

        return CurrencyExchangeRates.TryConvertToCny(nativePerMillion, pricing.Currency, out var cnyPerMillion)
            ? cnyPerMillion * MillionsPerHundredMillionTokens
            : null;
    }
}
