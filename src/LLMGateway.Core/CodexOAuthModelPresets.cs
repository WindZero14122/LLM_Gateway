namespace LLMGateway.Core;

/// <summary>
/// Reference metadata for exact Codex model IDs, not a list of account entitlements.
/// Context and native inputs follow the Codex catalog. Prices are Standard short-context
/// API equivalents (USD per million tokens), not ChatGPT subscription charges.
/// See docs/model-pricing-2026.md for sources and limits.
/// </summary>
public sealed record CodexOAuthModelPreset(int ContextTokens, ProviderModelPricing Pricing, bool NativeAudio = false);

public static class CodexOAuthModelPresets
{
    private static readonly Dictionary<string, CodexOAuthModelPreset> Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-6.3-astra"] = new(272_000, new(8m, 0.40m, null, 40m, "USD"), NativeAudio: true),
        ["gpt-6.2-astra"] = new(272_000, new(8m, 0.40m, null, 40m, "USD")),
        ["gpt-6.2-sol"]   = new(500_000, new(2m, 0.10m, null, 10m, "USD")),
        ["gpt-6.1-terra"] = new(500_000, new(1m, 0.05m, null, 5m, "USD")),
        ["gpt-6.1-sol"]   = new(500_000, new(2m, 0.10m, null, 10m, "USD")),
        ["gpt-6-astra"]   = new(272_000, new(10m, 1m, null, 50m, "USD")),
        ["gpt-6-sol"]     = new(272_000, new(2m, 0.20m, null, 10m, "USD")),
        ["gpt-6-luna"]    = new(272_000, new(0.10m, 0.01m, null, 0.50m, "USD")),
        ["gpt-5.6-luna"]  = new(272_000, new(0.20m, 0.02m, null, 1.20m, "USD"))
    };

    public static CodexOAuthModelPreset? TryGet(ProviderKind? providerKind, string? id)
        => providerKind == ProviderKind.CodexOAuth && !string.IsNullOrWhiteSpace(id)
            ? Presets.GetValueOrDefault(id.Trim())
            : null;

    // Only filter import suggestions. Existing models and manual IDs remain user-controlled.
    public static bool IsRetired(string id)
    {
        var slug = id.Trim();
        return slug.Equals("gpt-5.6", StringComparison.OrdinalIgnoreCase) ||
               (slug.StartsWith("gpt-5.6-", StringComparison.OrdinalIgnoreCase) &&
                !slug.Equals("gpt-5.6-luna", StringComparison.OrdinalIgnoreCase) &&
                !slug.StartsWith("gpt-5.6-luna-", StringComparison.OrdinalIgnoreCase));
    }
}
