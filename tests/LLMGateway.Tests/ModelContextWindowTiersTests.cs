using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class ModelContextWindowTiersTests
{
    [Fact]
    public void Presets_match_the_editor_options_and_keep_the_global_default_at_256k()
    {
        Assert.Equal(256_000, ModelContextWindowTiers.DefaultTokenCount);
        Assert.Equal(
            new[] { 4_000, 8_000, 16_000, 32_000, 128_000, 200_000, 256_000, 272_000, 273_000, 300_000, 372_000, 400_000, 500_000, 512_000, 1_024_000 },
            ModelContextWindowTiers.Options.Select(static option => option.TokenCount));
    }

    [Theory]
    [InlineData(ProviderKind.CodexOAuth)]
    [InlineData(ProviderKind.AntigravityOAuth)]
    public void New_OAuth_models_default_to_1024k(ProviderKind providerKind)
        => Assert.Equal(
            1_024_000,
            ModelContextWindowTiers.GetProviderSpecificNewModelDefaultTokenCount(providerKind));

    [Theory]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey)]
    [InlineData(ProviderKind.WorkBuddyOAuth)]
    public void Other_new_models_keep_the_existing_implicit_context_default(ProviderKind providerKind)
    {
        Assert.Null(ModelContextWindowTiers.GetProviderSpecificNewModelDefaultTokenCount(providerKind));
        Assert.Equal(256_000, ModelContextWindowTiers.Normalize(null));
    }

    [Theory]
    [InlineData(ProviderKind.CodexOAuth)]
    [InlineData(ProviderKind.AntigravityOAuth)]
    public void Unset_stored_OAuth_context_uses_1024k_but_explicit_values_are_preserved(ProviderKind providerKind)
    {
        Assert.Equal(1_024_000, ModelContextWindowTiers.ResolveStored(null, providerKind));
        Assert.Equal(256_000, ModelContextWindowTiers.ResolveStored(256_000, providerKind));
    }

    [Fact]
    public void Unset_stored_non_OAuth_context_keeps_the_global_default()
        => Assert.Equal(
            ModelContextWindowTiers.DefaultTokenCount,
            ModelContextWindowTiers.ResolveStored(null, ProviderKind.OpenAiCompatibleApiKey));

    [Theory]
    [InlineData(4_000)]
    [InlineData(128_000)]
    [InlineData(272_000)]
    [InlineData(273_000)]
    [InlineData(300_000)]
    [InlineData(500_000)]
    [InlineData(1_024_000)]
    public void Normalize_preserves_supported_context_sizes(int value)
        => Assert.Equal(value, ModelContextWindowTiers.Normalize(value));

    [Fact]
    public void Normalize_uses_the_256k_default_for_unset_or_unsupported_values()
    {
        Assert.Equal(ModelContextWindowTiers.DefaultTokenCount, ModelContextWindowTiers.Normalize(null));
        Assert.Equal(ModelContextWindowTiers.DefaultTokenCount, ModelContextWindowTiers.Normalize(123_456));
    }
}
