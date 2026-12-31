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
    public void RepairConfiguration_preserves_bom_and_first_connection_backup()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model_context_window = 400000\r\nmodel = \"gpt-6-luna\"\r\n[features]\r\nx = true\r\n";
        var applied = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");
        var broken = applied.Replace("# llm-gateway-prior-root-slot: model_context_window\r\n", "", StringComparison.Ordinal);
        var manager = new CodexIntegrationManager(() => _profile);
        var firstBackup = manager.GetStatus().BackupPath;
        File.WriteAllText(firstBackup, "old backup");
        var encoding = new System.Text.UTF8Encoding(true);
        File.WriteAllText(path, broken, encoding);
        var before = File.ReadAllBytes(path);

        Assert.True(manager.GetStatus().CanRepairConfiguration);
        var repairBackup = manager.RepairConfiguration();
        Assert.Equal(before, File.ReadAllBytes(repairBackup));
        Assert.Equal("old backup", File.ReadAllText(firstBackup));
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(applied)).ToArray(), File.ReadAllBytes(path));
        Assert.Equal(CodexUserConfigStatus.Applied, manager.GetStatus().ConfigStatus);
        Assert.False(manager.GetStatus().CanRepairConfiguration);
        Assert.Throws<InvalidOperationException>(() => manager.RepairConfiguration());
        Assert.Equal(3, Directory.GetFiles(_profile).Length);
    }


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
    public void Native_subagent_only_write_works_without_gateway_connection_or_catalog()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        File.WriteAllText(path, "model = \"gpt-6-luna\"\n[features]\nweb_search = true\n");
        var manager = new CodexIntegrationManager(() => _profile);

        manager.ApplyNativeSubagent(new CodexSubagentTarget(false, "gpt-6-sol", "high",
            ModelFollowsMain: false, ReasoningFollowsMain: false));

        var inspection = manager.GetSubagentStatus().Inspection;
        Assert.Equal(CodexSubagentConfigStatus.Applied, inspection.Status);
        Assert.Equal("gpt-6-sol", inspection.ManagedModelSlug);
        Assert.Equal("high", inspection.ManagedReasoningEffort);
        Assert.False(File.Exists(manager.GetStatus().CatalogPath));
    }

    [Fact]
    public void Refresh_unmasks_catalog_context_and_restore_recovers_native_overrides()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"gpt-6-luna\"\nmodel_context_window = 400000\nmodel_auto_compact_token_limit = 360000\n[features]\nx = true\n";
        const string catalog512k = """{"models":[{"slug":"gpt-6-luna","context_window":512000,"max_context_window":512000,"auto_compact_token_limit":460800}]}""";
        File.WriteAllText(path, original);
        var manager = new CodexIntegrationManager(() => _profile);
        manager.Apply("dpapi:v1:AQ==", Catalog, 8317);

        Assert.Equal(new CodexUserConfigNativeContext(null, null, true), manager.GetNativeContext());
        var oldConfig = CodexUserConfigEditor.ApplyNativeContext(File.ReadAllText(path), 400_000, 360_000);
        File.WriteAllText(path, oldConfig);
        Assert.Equal(new CodexUserConfigNativeContext(400_000, 360_000, true), manager.GetNativeContext());

        manager.Refresh(catalog512k);

        Assert.Equal(new CodexUserConfigNativeContext(null, null, true), manager.GetNativeContext());
        Assert.Contains("512000", File.ReadAllText(manager.GetStatus().CatalogPath), StringComparison.Ordinal);
        var refreshed = File.ReadAllText(path);
        Assert.Throws<InvalidOperationException>(() => manager.ApplyNativeContext(400_000));
        Assert.Throws<InvalidOperationException>(() => manager.ApplyNativeContext(null));
        Assert.Equal(refreshed, File.ReadAllText(path));

        manager.Restore();
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(new CodexUserConfigNativeContext(400_000, 360_000, false), manager.GetNativeContext());
        Assert.Equal(new CodexUserConfigNativeContext(512_000, 360_000, false), manager.ApplyNativeContext(512_000));
    }

    [Fact]
    public void Disconnected_native_context_replaces_400k_with_512k_without_a_gateway_catalog()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"gpt-6-luna\"\nmodel_context_window = 400000\nmodel_auto_compact_token_limit = 360000\n[features]\nx = true\n";
        File.WriteAllText(path, original);
        var manager = new CodexIntegrationManager(() => _profile);

        Assert.Equal(new CodexUserConfigNativeContext(512_000, 360_000, false), manager.ApplyNativeContext(512_000));
        Assert.Equal(original.Replace("400000", "512000", StringComparison.Ordinal), File.ReadAllText(path));
        Assert.False(File.Exists(manager.GetStatus().CatalogPath));
        Assert.Equal(new CodexUserConfigNativeContext(null, 360_000, false), manager.ApplyNativeContext(null));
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
    public void Apply_with_subagent_selection_writes_both_policies_in_one_config_revision()
    {
        var manager = new CodexIntegrationManager(() => _profile);
        manager.Apply(
            "dpapi:v1:AQ==",
            Catalog,
            8317,
            new CodexSubagentSelection(CodexSubagentSelectionKind.Model, "Flash", "high"));

        var config = File.ReadAllText(manager.GetStatus().ConfigPath);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(config));
        var subagent = CodexSubagentConfigEditor.Inspect(config);
        Assert.Equal(CodexSubagentConfigStatus.Applied, subagent.Status);
        Assert.Equal("llmgw_id_flash-id", subagent.ManagedModelSlug);
        Assert.Equal("high", subagent.ManagedReasoningEffort);
    }

    [Fact]
    public void Apply_with_native_subagent_selection_restores_prior_agents_values()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"gpt-6-luna\"\n[agents]\ndefault_subagent_model = \"native-model\"\ndefault_subagent_reasoning_effort = \"medium\"\n";
        File.WriteAllText(path, original);
        var manager = new CodexIntegrationManager(() => _profile);

        manager.Apply("dpapi:v1:AQ==", Catalog, 8317, new CodexSubagentSelection(CodexSubagentSelectionKind.Model, "Flash", "high"));
        manager.Refresh("dpapi:v1:AQ==", Catalog, CodexSubagentSelection.Native);

        var config = File.ReadAllText(path);
        Assert.Contains("default_subagent_model = \"native-model\"", config);
        Assert.Equal(CodexSubagentConfigStatus.NotApplied, CodexSubagentConfigEditor.Inspect(config).Status);
        manager.Restore();
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void Restore_after_refresh_to_follow_main_restores_native_agents_and_keeps_unrelated_values()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"gpt-6-luna\"\nmodel_reasoning_effort = \"low\"\n[agents]\ndefault_subagent_model = \"native-model\"\ndefault_subagent_reasoning_effort = \"medium\"\nmax_concurrency = 4\n";
        File.WriteAllText(path, original);
        var manager = new CodexIntegrationManager(() => _profile);

        manager.Apply("dpapi:v1:AQ==", Catalog, 8317, new CodexSubagentSelection(CodexSubagentSelectionKind.Model, "Flash", "high"));
        manager.Refresh("dpapi:v1:AQ==", Catalog, CodexSubagentSelection.FollowMain);
        manager.Restore();

        var restored = File.ReadAllText(path);
        Assert.Contains("default_subagent_model = \"native-model\"", restored);
        Assert.Contains("default_subagent_reasoning_effort = \"medium\"", restored);
        Assert.Contains("max_concurrency = 4", restored);
        Assert.Contains("model = \"gpt-6-luna\"", restored);
        Assert.Contains("model_reasoning_effort = \"low\"", restored);
        Assert.Equal(CodexUserConfigStatus.NotApplied, CodexUserConfigEditor.Inspect(restored));
        Assert.Equal(CodexSubagentConfigStatus.NotApplied, CodexSubagentConfigEditor.Inspect(restored).Status);
    }

    [Fact]
    public void Restore_rejects_corrupt_subagent_block_without_changing_profile_files()
    {
        var manager = new CodexIntegrationManager(() => _profile);
        manager.Apply("dpapi:v1:AQ==", Catalog, 8317, new CodexSubagentSelection(CodexSubagentSelectionKind.Model, "Flash", "high"));
        var configPath = manager.GetStatus().ConfigPath;
        var config = File.ReadAllText(configPath).Replace(
            "default_subagent_model = \"llmgw_id_flash-id\"",
            "default_subagent_model = \"tampered-model\"",
            StringComparison.Ordinal);
        File.WriteAllText(configPath, config);
        var before = Directory.GetFiles(_profile, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(_profile, path), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

        Assert.Throws<InvalidOperationException>(() => manager.Restore());

        var after = Directory.GetFiles(_profile, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(_profile, path), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(before.Keys.Order(StringComparer.OrdinalIgnoreCase), after.Keys.Order(StringComparer.OrdinalIgnoreCase));
        foreach (var (relativePath, bytes) in before)
            Assert.Equal(bytes, after[relativePath]);
    }

    [Fact]
    public void Restore_removes_managed_subagent_settings_but_keeps_unmanaged_agents_values()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"gpt-6-luna\"\n[agents]\nmax_concurrency = 4\n";
        File.WriteAllText(path, original);
        var manager = new CodexIntegrationManager(() => _profile);
        manager.Apply("dpapi:v1:AQ==", Catalog, 8317, CodexSubagentSelection.FollowMain);

        manager.Restore();

        var restored = File.ReadAllText(path);
        Assert.Contains("max_concurrency = 4", restored);
        Assert.DoesNotContain("LLM Gateway Codex subagent", restored);
    }

    [Fact]
    public void Restore_preserves_an_existing_model_context_window_override()
    {
        Directory.CreateDirectory(_profile);
        var path = Path.Combine(_profile, "config.toml");
        const string original = "model = \"gpt-6-luna\"\nmodel_context_window = 372000\n";
        File.WriteAllText(path, original);
        var manager = new CodexIntegrationManager(() => _profile);

        manager.Apply("dpapi:v1:AQ==", Catalog, 8317, CodexSubagentSelection.Native);
        manager.Restore();

        Assert.Equal(original, File.ReadAllText(path));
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
