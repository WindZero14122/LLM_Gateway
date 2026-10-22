using LLMGateway.Core;
using LLMGateway.App;

namespace LLMGateway.Tests;

/// <summary>
/// Covers real integration writes and the config transformation used by Refresh.
/// The manager source is linked without a WinUI App project reference.
/// </summary>
public sealed class CodexIntegrationManagerTests : IDisposable
{
    private readonly string _profile = Path.Combine(Path.GetTempPath(), "llmgw-subagent-" + Guid.NewGuid().ToString("N"));
    private const string Catalog = """{"models":[{"slug":"llmgw_id_flash-id","display_name":"Flash"}]}""";

    [Fact]
    public void ApplySubagent_rejects_disconnected_profile_without_changing_files()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"gpt-6-luna\"\n";
        File.WriteAllText(path, original);
        var manager = new CodexIntegrationManager(() => _profile);

        Assert.Throws<InvalidOperationException>(() => manager.ApplySubagent(new CodexSubagentTarget(false, "Flash")));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_profile));
    }

    [Fact]
    public void ApplySubagent_resolves_catalog_identity_and_rejects_stale_selection()
    {
        var manager = new CodexIntegrationManager(() => _profile);
        manager.Apply("dpapi:v1:AQ==", Catalog, 8317);
        manager.ApplySubagent(new CodexSubagentTarget(false, "Flash", "high"));
        Assert.Equal("llmgw_id_flash-id", manager.GetSubagentStatus().Inspection.ManagedModelSlug);
        var before = File.ReadAllText(manager.GetStatus().ConfigPath);

        Assert.Throws<InvalidOperationException>(() => manager.ApplySubagent(new CodexSubagentTarget(false, "missing")));
        Assert.Equal(before, File.ReadAllText(manager.GetStatus().ConfigPath));
    }

    [Fact]
    public void Refresh_repairs_existing_managed_subagent_on_disk_and_restores_original()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"Flash\"\n[agents]\ndefault_subagent_model = \"gpt-6-luna\"\n";
        File.WriteAllText(path, CodexSubagentConfigEditor.Apply(original, new CodexSubagentTarget(false, "Flash", "high")));
        var manager = new CodexIntegrationManager(() => _profile);
        // Simulate the old catalog before stable IDs were introduced.
        manager.Apply("dpapi:v1:AQ==", """{"models":[{"slug":"Flash","display_name":"Flash"}]}""", 8321);

        manager.Refresh(Catalog);

        Assert.Equal("llmgw_id_flash-id", manager.GetSubagentStatus().Inspection.ManagedModelSlug);
        Assert.Contains("model = \"llmgw_id_flash-id\"", File.ReadAllText(path));
        Assert.Equal(8321, CodexUserConfigEditor.ReadManagedGatewayPort(File.ReadAllText(path)));
        manager.RestoreSubagent();
        manager.Restore();
        Assert.Equal(original, File.ReadAllText(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_profile)) Directory.Delete(_profile, recursive: true);
    }

    [Fact]
    public void Refresh_migrates_legacy_selection_and_keeps_configured_gateway_port()
    {
        const string original = "model = \"小米MiMo/MiMo-v2.6-Flash\"\n[features]\nx = true\n";
        var modelSlug = CodexModelIdAlias.ToSlug("小米MiMo/MiMo-v2.6-Flash");
        var catalog = $$"""{"models":[{"slug":"{{modelSlug}}","display_name":"小米MiMo/MiMo-v2.6-Flash"}]}""";
        var managed = CodexUserConfigEditor.Apply(original, "catalog.json", 8321, "auth.ps1");

        var refreshed = CodexUserConfigEditor.Apply(
            managed,
            "catalog.json",
            CodexUserConfigEditor.ReadManagedGatewayPort(managed),
            "auth.ps1",
            catalog);

        Assert.Equal(8321, CodexUserConfigEditor.ReadManagedGatewayPort(refreshed));
        Assert.Contains($"model = \"{modelSlug}\"", refreshed);
        Assert.Equal(original, CodexUserConfigEditor.Restore(refreshed));
    }
}
