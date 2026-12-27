using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class CodexModelCatalogDeclarationSyncTests
{
    [Fact]
    public void Gateway_context_declaration_must_match_the_exact_merged_row()
    {
        const string gateway = """{"models":[{"slug":"gpt-6.1-sol","context_window":372000,"max_context_window":372000,"effective_context_window_percent":95,"auto_compact_token_limit":334800}]}""";
        const string merged = """{"models":[{"slug":"gpt-6.1-sol","context_window":372000,"max_context_window":372000,"effective_context_window_percent":95,"auto_compact_token_limit":334800}]}""";

        var declaration = Assert.Single(CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, merged));
        Assert.Equal("gpt-6.1-sol", declaration.Slug);
        Assert.Equal(372000, declaration.ContextWindow);
        Assert.Equal(372000, declaration.MaxContextWindow);
        Assert.Equal(95, declaration.EffectiveContextWindowPercent);
        Assert.Equal(334800, declaration.AutoCompactTokenLimit);
    }

    [Fact]
    public void Statistics_uses_native_context_window_and_allows_native_defaults()
    {
        const string gateway = """
            {"connection_mode":"statistics","models":[{"slug":"gpt-native","context_window":32000},
                                                       {"slug":"gpt-not-installed","context_window":40000}]}
            """;
        const string merged = """{"models":[{"slug":"gpt-native","context_window":900000}]}""";
        var declaration = Assert.Single(CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, merged));
        Assert.Equal("gpt-native", declaration.Slug);
        Assert.Equal(900000, declaration.ContextWindow);
        Assert.Null(declaration.AutoCompactTokenLimit);
    }

    [Theory]
    [InlineData("max_context_window", "null")]
    [InlineData("effective_context_window_percent", "90")]
    [InlineData("auto_compact_token_limit", "null")]
    public void Missing_or_mismatched_context_fields_fail_closed(string field, string mergedValue)
    {
        const string gateway = """{"models":[{"slug":"gpt-6.1-sol","context_window":372000,"max_context_window":372000,"effective_context_window_percent":95,"auto_compact_token_limit":334800}]}""";
        const string merged = """{"models":[{"slug":"gpt-6.1-sol","context_window":372000,"max_context_window":372000,"effective_context_window_percent":95,"auto_compact_token_limit":334800}]}""";
        var root = System.Text.Json.Nodes.JsonNode.Parse(merged)!;
        root["models"]![0]![field] = System.Text.Json.Nodes.JsonNode.Parse(mergedValue);
        Assert.Throws<InvalidOperationException>(() => CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, root.ToJsonString()));
    }

    [Fact]
    public void Native_approval_route_is_not_fabricated_or_context_validated()
    {
        const string gateway = """{"models":[{"slug":"codex-auto-review","visibility":"hide","supported_in_api":true}]}""";
        const string merged = """{"models":[{"slug":"gpt-5.5","context_window":400000}]}""";
        Assert.Empty(CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, merged));
    }

    [Fact]
    public void Merge_only_context_cap_must_not_leak_into_the_saved_catalog()
    {
        const string gateway = """{"models":[{"slug":"codex-auto-review","visibility":"hide","unified_context_window_cap":400000}]}""";
        const string nativeMerged = """{"models":[{"slug":"codex-auto-review","visibility":"hide","context_window":512000,"max_context_window":512000}]}""";
        const string leakedMerged = """{"models":[{"slug":"codex-auto-review","visibility":"hide","unified_context_window_cap":400000}]}""";
        const string rootLeakedMerged = """{"unified_context_window_cap":400000,"models":[{"slug":"codex-auto-review","visibility":"hide","context_window":400000,"max_context_window":400000}]}""";
        Assert.Empty(CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, nativeMerged));
        Assert.Throws<InvalidOperationException>(() => CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, leakedMerged));
        Assert.Throws<InvalidOperationException>(() => CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, rootLeakedMerged));
    }

    [Fact]
    public void Statistics_unified_cap_rejects_exceeding_rows_and_accepts_capped_rows()
    {
        const string gateway = """
            {"connection_mode":"statistics","unified_context_window_cap":400000,
             "models":[{"slug":"gpt-native","context_window":400000}]}
            """;
        const string validMerged = """{"models":[{"slug":"gpt-native","context_window":400000,"max_context_window":400000,"auto_compact_token_limit":360000}]}""";
        const string exceedingMerged = """{"models":[{"slug":"gpt-native","context_window":500000,"max_context_window":872000}]}""";
        const string exceedingCompact = """{"models":[{"slug":"gpt-native","context_window":400000,"max_context_window":400000,"auto_compact_token_limit":410000}]}""";

        var declaration = Assert.Single(CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, validMerged));
        Assert.Equal(400_000, declaration.ContextWindow);
        Assert.Equal(400_000, declaration.MaxContextWindow);
        Assert.Equal(360_000, declaration.AutoCompactTokenLimit);
        Assert.Throws<InvalidOperationException>(() => CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, exceedingMerged));
        Assert.Throws<InvalidOperationException>(() => CodexModelCatalogSyncService.ValidateContextDeclarations(gateway, exceedingCompact));
    }
}
