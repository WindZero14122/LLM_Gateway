using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class CodexModelCatalogSyncServiceTests
{
    [Fact]
    public void ParseFirstPartyCatalog_orders_models_and_efforts_and_uses_slug_as_display_fallback()
    {
        var catalog = CodexModelCatalogSyncService.ParseFirstPartyCatalog("""
            {
              "models": [
                {
                  "slug": "zeta",
                  "display_name": "Zeta",
                  "supported_reasoning_levels": [{"effort":"high"},{"effort":"low"}]
                },
                {"slug":"alpha","supported_reasoning_levels":[]}
              ]
            }
            """);

        Assert.Equal(["alpha", "zeta"], catalog.Models.Select(static model => model.Slug));
        Assert.Equal("alpha", catalog.Models[0].DisplayName);
        Assert.Empty(catalog.Models[0].ReasoningEfforts);
        Assert.Equal(["high", "low"], catalog.Models[1].ReasoningEfforts);
    }

    [Theory]
    [InlineData("""{"models":[{"display_name":"missing slug"}]}""")]
    [InlineData("""{"models":[{"slug":"a"},{"slug":"a"}]}""")]
    [InlineData("""{"models":[{"slug":"a","supported_reasoning_levels":[{"effort":""}]}]}""")]
    [InlineData("""{"models":[{"slug":"a","supported_reasoning_levels":[{"effort":"low"},{"effort":"low"}]}]}""")]
    [InlineData("""{"models":[]}""")]
    [InlineData("""{"models":{}}""")]
    [InlineData("""not-json""")]
    public void ParseFirstPartyCatalog_rejects_invalid_catalogs(string json)
        => Assert.Throws<InvalidOperationException>(() => CodexModelCatalogSyncService.ParseFirstPartyCatalog(json));
}
