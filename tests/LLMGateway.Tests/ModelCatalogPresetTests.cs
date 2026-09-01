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

    [Fact]
    public void Unknown_architecture_does_not_invent_metadata()
    {
        Assert.Null(ModelCatalogPresets.TryGet("my-private-model"));
    }
}
