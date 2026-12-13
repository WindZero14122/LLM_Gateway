namespace LLMGateway.Core;

/// <summary>Model context-window presets offered by the editor, measured in tokens.</summary>
public sealed record ModelContextWindowTier(int TokenCount, string Label);

public static class ModelContextWindowTiers
{
    public const int DefaultTokenCount = 256_000;
    public const int OAuthNewModelDefaultTokenCount = 1_024_000;

    public static int? GetProviderSpecificNewModelDefaultTokenCount(ProviderKind providerKind, string? modelId = null)
        => CodexOAuthModelPresets.TryGet(providerKind, modelId)?.ContextTokens
           ?? (providerKind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth
               ? OAuthNewModelDefaultTokenCount
               : (int?)null);

    public static int ResolveStored(
        int? storedTokenCount,
        ProviderKind providerKind)
        => providerKind == ProviderKind.Basalt && storedTokenCount is > 0 and <= 1_048_576
            ? storedTokenCount.Value
            : storedTokenCount is null
            ? GetProviderSpecificNewModelDefaultTokenCount(providerKind) ?? DefaultTokenCount
            : Normalize(storedTokenCount);

    /// <summary>Standard context-window tiers used by Codex native and unified declarations.</summary>
    public static IReadOnlyList<ModelContextWindowTier> CodexStandardTiers { get; } = Array.AsReadOnly(new ModelContextWindowTier[]
    {
        new(256_000, "256k"),
        new(272_000, "272k"),
        new(300_000, "300k"),
        new(400_000, "400k"),
        new(512_000, "512k"),
        new(1_024_000, "1024k")
    });

    public static IReadOnlyList<ModelContextWindowTier> Options { get; } = Array.AsReadOnly(new ModelContextWindowTier[]
    {
        new(4_000, "4k"),
        new(8_000, "8k"),
        new(16_000, "16k"),
        new(32_000, "32k"),
        new(128_000, "128k"),
        new(200_000, "200k"),
        new(256_000, "256k"),
        new(272_000, "272k"),
        new(273_000, "273k"),
        new(300_000, "300k"),
        new(372_000, "372k"),
        new(400_000, "400k"),
        new(500_000, "500k"),
        new(512_000, "512k"),
        new(1_024_000, "1024k")
    });

    public static int Normalize(int? tokenCount)
        => tokenCount is { } value && Options.Any(option => option.TokenCount == value)
            ? value
            : DefaultTokenCount;

}
