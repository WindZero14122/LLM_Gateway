namespace LLMGateway.Core.Usage;

/// <summary>Converts native model costs to the single currency used by reports.</summary>
public static class UsageCostConversion
{
    public static decimal? ToReportingCny(decimal? amount, string? currency)
    {
        if (amount is not { } value)
        {
            return null;
        }

        return CurrencyExchangeRates.TryConvertToCny(value, currency, out var converted)
            ? converted
            : null;
    }

    public static decimal? SumToReportingCny(IEnumerable<UsageAttempt> attempts)
    {
        ArgumentNullException.ThrowIfNull(attempts);

        var priced = attempts.Where(static attempt => attempt.EstimatedCost is not null).ToArray();
        if (priced.Length == 0)
        {
            return null;
        }

        decimal total = 0m;
        foreach (var attempt in priced)
        {
            if (ToReportingCny(attempt.EstimatedCost, attempt.PriceSnapshot?.Currency) is not { } converted)
            {
                return null;
            }

            total += converted;
        }

        return decimal.Round(total, 6, MidpointRounding.AwayFromZero);
    }
}
