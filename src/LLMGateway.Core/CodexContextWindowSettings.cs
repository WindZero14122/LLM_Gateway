using System.Globalization;

namespace LLMGateway.Core;

/// <summary>Optional upper bound for context windows advertised to Codex clients.</summary>
public sealed record CodexContextWindowSettings(bool Enabled = false, int TokenCount = 400_000)
{
    public const string EnabledSettingKey = "Codex.UnifiedContextWindowEnabled";
    public const string TokenCountSettingKey = "Codex.UnifiedContextWindowTokens";
    public const int DefaultTokenCount = 400_000;

    public static string[] SettingKeys =>
    [
        EnabledSettingKey, TokenCountSettingKey
    ];

    public static IReadOnlyList<ModelContextWindowTier> Options { get; } = Array.AsReadOnly(
        ModelContextWindowTiers.Options.Where(static option => option.TokenCount is >= 128_000 and <= 1_024_000).ToArray());

    public static CodexContextWindowSettings FromSettings(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var enabled = values.TryGetValue(EnabledSettingKey, out var enabledValue) &&
            string.Equals(enabledValue, "true", StringComparison.Ordinal);
        var tokens = values.TryGetValue(TokenCountSettingKey, out var tokenValue) &&
            int.TryParse(tokenValue, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
            Options.Any(option => option.TokenCount == parsed)
                ? parsed
                : DefaultTokenCount;
        return new CodexContextWindowSettings(enabled, tokens);
    }

    public int Resolve(int actualTokenCount) => Enabled ? Math.Min(actualTokenCount, TokenCount) : actualTokenCount;
}
