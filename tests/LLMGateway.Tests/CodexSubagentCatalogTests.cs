using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexSubagentCatalogTests
{
    private const string Catalog = """{"models":[{"slug":"llmgw_id_flash-id","display_name":"Flash"}]}""";

    [Theory]
    [InlineData("Flash")]
    [InlineData("竞速池/闪电")]
    public void Refresh_repairs_legacy_subagent_selection_and_preserves_effort_and_restore(string publicId)
    {
        const string original = "model = \"gpt-6-luna\"\r\n[agents]\r\nmax_threads = 4\r\ndefault_subagent_model = \"gpt-6-luna\" # original\r\ndefault_subagent_reasoning_effort = \"low\"\r\n";
        var catalog = $$"""{"models":[{"slug":"llmgw_id_flash-id","display_name":"{{publicId}}"}]}""";
        var legacy = CodexSubagentConfigEditor.Apply(original,
            new CodexSubagentTarget(false, CodexModelIdAlias.ToSlug(publicId), "high"));
        var connected = CodexUserConfigEditor.Apply(legacy, "catalog.json", 8321, "auth.ps1");

        var refreshed = CodexUserConfigEditor.Apply(connected, "catalog.json", 8321, "auth.ps1", catalog);

        var inspection = CodexSubagentConfigEditor.Inspect(refreshed);
        Assert.Equal(CodexSubagentConfigStatus.Applied, inspection.Status);
        Assert.Equal("llmgw_id_flash-id", inspection.ManagedModelSlug);
        Assert.Equal("high", inspection.ManagedReasoningEffort);
        Assert.Equal("gpt-6-luna", inspection.PriorModel);
        Assert.Contains("max_threads = 4\r\n", refreshed);
        Assert.Equal(8321, CodexUserConfigEditor.ReadManagedGatewayPort(refreshed));
        Assert.Equal(refreshed, CodexUserConfigEditor.Apply(refreshed, "catalog.json", 8321, "auth.ps1", catalog));
        Assert.Equal(original, CodexSubagentConfigEditor.Restore(CodexUserConfigEditor.Restore(refreshed)));
    }

    [Fact]
    public void Reconcile_does_not_take_over_unmanaged_settings_or_follow_main()
    {
        const string unmanaged = "[agents]\ndefault_subagent_model = \"Flash\"\n";
        Assert.Equal(unmanaged, CodexSubagentConfigEditor.ReconcileCatalog(unmanaged, Catalog));
        var followMain = CodexSubagentConfigEditor.Apply(unmanaged, new CodexSubagentTarget(true));
        Assert.Equal(followMain, CodexSubagentConfigEditor.ReconcileCatalog(followMain, Catalog));
    }

    [Fact]
    public void Reconcile_does_not_overwrite_edited_managed_block_or_missing_model()
    {
        var managed = CodexSubagentConfigEditor.Apply("", new CodexSubagentTarget(false, "Flash", "high"));
        var edited = managed.Replace("default_subagent_model = \"Flash\"", "default_subagent_model = \"user-choice\"");
        Assert.Equal(CodexSubagentConfigStatus.Invalid, CodexSubagentConfigEditor.Inspect(edited).Status);
        Assert.Equal(edited, CodexSubagentConfigEditor.ReconcileCatalog(edited, Catalog));
        Assert.Equal(managed, CodexSubagentConfigEditor.ReconcileCatalog(managed, """{"models":[]}"""));
    }

    [Fact]
    public void Resolver_prefers_exact_slug_and_refuses_ambiguous_display_alias()
    {
        const string ambiguous = """{"models":[{"slug":"one","display_name":"Flash"},{"slug":"two","display_name":"Flash"}]}""";
        Assert.Null(CodexModelIdAlias.ResolveCatalogSlug("Flash", ambiguous));
        const string exact = """{"models":[{"slug":"one","display_name":"Flash"},{"slug":"Flash","display_name":"Other"}]}""";
        Assert.Equal("Flash", CodexModelIdAlias.ResolveCatalogSlug("Flash", exact));
        Assert.Equal("llmgw_id_flash-id", CodexModelIdAlias.ToCatalogSlug("Flash", "flash-id"));
        Assert.Equal("Flash", CodexModelIdAlias.ToCatalogSlug("Flash", null));
    }

    [Fact]
    public void Stable_selection_survives_public_name_change()
    {
        var managed = CodexSubagentConfigEditor.Apply("", new CodexSubagentTarget(false, "llmgw_id_flash-id"));
        const string renamed = """{"models":[{"slug":"llmgw_id_flash-id","display_name":"Renamed"}]}""";
        Assert.Equal(managed, CodexSubagentConfigEditor.ReconcileCatalog(managed, renamed));
    }

    [Fact]
    public void Reasoning_effort_tiers_ordered_from_low_to_max()
    {
        var unsorted = new[] { "high", "low", "max", "medium", "xhigh" };
        var ordered = unsorted.OrderBy(effort => effort.ToLowerInvariant() switch
        {
            "none" => 0,
            "minimal" => 1,
            "low" => 2,
            "medium" => 3,
            "high" => 4,
            "xhigh" => 5,
            "max" => 6,
            "ultra" => 7,
            _ => 99
        }).ToArray();

        Assert.Equal(new[] { "low", "medium", "high", "xhigh", "max" }, ordered);
    }
}