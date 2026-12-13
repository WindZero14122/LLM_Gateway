using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class ModelCatalogPresetTests
{
    [Fact]
    public void DeepSeek_v4_flash_has_price_and_architecture_metadata()
    {
        var price = ModelPricePresets.TryGet("DeepSeek/deepseek-v4-flash");
        var architecture = ModelCatalogPresets.TryGet("deepseek-v4-flash");

        Assert.NotNull(price);
        Assert.Equal(1m, price!.InputPerMillionTokens);
        Assert.Equal(2m, price.OutputPerMillionTokens);
        Assert.Equal("CNY", price.Currency);
        Assert.NotNull(architecture);
        Assert.Contains("MoE", architecture!.Architecture, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1M", architecture.ContextWindow, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("gpt-6.3-astra", 272_000, 8, 0.40, 40)]
    [InlineData("gpt-6.2-astra", 272_000, 8, 0.40, 40)]
    [InlineData("gpt-6.2-sol", 500_000, 2, 0.10, 10)]
    [InlineData("gpt-6.1-terra", 500_000, 1, 0.05, 5)]
    [InlineData("gpt-6.1-sol", 500_000, 2, 0.10, 10)]
    [InlineData("gpt-6-astra", 272_000, 10, 1, 50)]
    [InlineData("gpt-6-sol", 272_000, 2, 0.20, 10)]
    [InlineData("gpt-6-luna", 272_000, 0.10, 0.01, 0.50)]
    [InlineData("gpt-5.6-luna", 272_000, 0.20, 0.02, 1.20)]
    public void Codex_prefills_1024k_without_changing_native_metadata_saved_context_or_reference_prices(
        string id, int nativeContext, double input, double cached, double output)
    {
        const ProviderKind kind = ProviderKind.CodexOAuth;
        var preset = Assert.IsType<CodexOAuthModelPreset>(CodexOAuthModelPresets.TryGet(kind, id));
        Assert.Equal(1_024_000, ModelContextWindowTiers.GetProviderSpecificNewModelDefaultTokenCount(kind, id));
        Assert.Null(ModelContextWindowTiers.GetProviderSpecificNewModelDefaultTokenCount(ProviderKind.OpenAiCompatibleApiKey, id));
        Assert.Equal(nativeContext, preset.ContextTokens);
        Assert.Equal(nativeContext, ModelContextWindowTiers.ResolveStored(nativeContext, kind));
        Assert.Equal(id == "gpt-6.3-astra", preset.NativeAudio);
        Assert.Equal(new ProviderModelPricing((decimal)input, (decimal)cached, null, (decimal)output, "USD"),
            ModelPricePresets.TryGet(id, kind));
        Assert.Null(ModelPricePresets.TryGet(id, ProviderKind.OpenAiCompatibleApiKey));
        Assert.Null(ModelPricePresets.TryGet(id + "-custom", kind));
        Assert.Null(ModelPricePresets.TryGet("other/" + id, kind));
    }

    [Fact]
    public void Unrecognized_Codex_models_keep_generic_defaults_without_estimated_prices()
    {
        Assert.False(CodexOAuthModelPresets.IsRetired("gpt-5.60-sol"));
        Assert.False(CodexOAuthModelPresets.IsRetired("gpt-5.6-luna-2026-01-01"));
        Assert.Null(ModelPricePresets.TryGet("gpt-5.6-sol", ProviderKind.CodexOAuth));
        Assert.Null(ModelPricePresets.TryGet("gpt-future", ProviderKind.CodexOAuth));
        Assert.Equal(1_024_000, ModelContextWindowTiers.GetProviderSpecificNewModelDefaultTokenCount(ProviderKind.CodexOAuth, "gpt-future"));
        Assert.Equal(1_024_000, ModelContextWindowTiers.ResolveStored(null, ProviderKind.CodexOAuth));
    }

    [Fact]
    public void Unknown_architecture_does_not_invent_metadata()
    {
        Assert.Null(ModelCatalogPresets.TryGet("my-private-model"));
    }
}
