namespace LLMGateway.Core;

/// <summary>
/// Fixed currency conversion used by usage reporting. Costs are reported in
/// CNY so requests priced in CNY and USD can be aggregated safely.
/// </summary>
public static class CurrencyExchangeRates
{
    /// <summary>Fixed reporting rate: 1 USD = 6.8 CNY.</summary>
    public const decimal UsdToCny = 6.8m;

    public const string ReportingCurrency = "CNY";

    /// <summary>
    /// Converts a configured model cost to the reporting currency. RMB is kept
    /// as a compatibility alias for CNY; unknown currencies are not guessed.
    /// </summary>
    public static bool TryConvertToCny(decimal amount, string? currency, out decimal converted)
    {
        switch (NormalizeCurrency(currency))
        {
            case "CNY":
                converted = amount;
                return true;
            case "USD":
                converted = amount * UsdToCny;
                return true;
            default:
                converted = default;
                return false;
        }
    }

    public static string? NormalizeCurrency(string? currency)
    {
        var normalized = string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();
        return normalized switch
        {
            "RMB" => "CNY",
            _ => normalized
        };
    }
}
