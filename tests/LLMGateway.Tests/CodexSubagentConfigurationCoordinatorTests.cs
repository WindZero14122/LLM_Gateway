using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

/// <summary>Exercises saved preference and real Codex config lifecycles together.</summary>
public sealed class CodexSubagentConfigurationCoordinatorTests : IDisposable
{
    private const string ProtectedKey = "dpapi:v1:AQ==";
    private const int GatewayPort = 8317;
    private const string OriginalConfig = "model = \"gpt-6-luna\"\n[agents]\nmax_concurrency = 4\n";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgw-subagent-coordinator-" + Guid.NewGuid().ToString("N"));
    private readonly string _profile;
    private readonly SqliteGatewayConfigurationRepository _repository;
    private readonly CodexIntegrationManager _integration;

    public CodexSubagentConfigurationCoordinatorTests()
    {
        _profile = Path.Combine(_root, "codex-profile");
        _repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        _integration = new CodexIntegrationManager(() => _profile);
    }

    [Fact]
    public async Task Offline_gateway_save_is_rejected_without_writing_codex_or_preferences()
    {
        await InitializeAsync();
        await AddModelAsync("model-flash", "vendor/flash");
        var coordinator = await CreateCoordinatorAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveAsync(Choice("model-flash", "vendor/flash")));

        Assert.False(Directory.Exists(_profile));
        Assert.Null(await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey));
    }

    [Fact]
    public async Task Connected_save_and_reconcile_direct_provider_model_preserves_gateway_source()
    {
        await InitializeAsync();
        await _repository.UpsertProviderAsync(new StoredProvider(
            "gemini-oauth", "Gemini OAuth", "https://example.test/v1", new WindowsDpapiSecretProtector().Protect("fixture-key"), true, 0));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
            "gemini-3.8-flash", "gemini-oauth", "gemini-3.8-flash", "Gemini 3.8 Flash (High)",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            true, 0,
            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts([ReasoningEffort.High])));

        var coordinator = await CreateCoordinatorAsync();
        var directChoice = new CodexSubagentOptions(
            Revision: 1,
            Enabled: true,
            FollowMainAgent: false,
            TargetExposedModelId: null,
            TargetProviderModelId: "gemini-3.8-flash",
            TargetPublicModelId: "Gemini OAuth/Gemini 3.8 Flash (High)",
            ReasoningEffort: "high",
            LastAppliedAt: null,
            LastVerifiedAt: null,
            ModelFollowsMain: false,
            ReasoningFollowsMain: false,
            ModelSource: CodexSubagentModelSource.Gateway,
            NativeModelSlug: "gpt-6-luna",
            NativeReasoningEffort: "high");

        var catalog = JsonSerializer.Serialize(new
        {
            models = new[]
            {
                new
                {
                    slug = CodexModelIdAlias.ToSlug("Gemini OAuth/Gemini 3.8 Flash (High)"),
                    supported_reasoning_levels = new[] { new { effort = "high" } }
                }
            }
        });

        await coordinator.ApplyIntegrationAsync(ProtectedKey, catalog, GatewayPort, connect: true, directChoice);

        var status = _integration.GetSubagentStatus().Inspection;
        Assert.Equal(CodexSubagentConfigStatus.Applied, status.Status);
        Assert.Equal(CodexModelIdAlias.ToSlug("Gemini OAuth/Gemini 3.8 Flash (High)"), status.ManagedModelSlug);
        Assert.Equal("high", status.ManagedReasoningEffort);
        Assert.Equal(CodexSubagentModelSource.Gateway, coordinator.Options.ModelSource);
        Assert.Equal("Gemini OAuth/Gemini 3.8 Flash (High)", coordinator.Options.TargetPublicModelId);
        Assert.Equal("gemini-3.8-flash", coordinator.Options.TargetProviderModelId);

        // Reload coordinator and verify that ReconcileManagedDiskState correctly resolves the direct provider candidate
        var reloadedCoordinator = await CreateCoordinatorAsync();
        Assert.Equal(CodexSubagentModelSource.Gateway, reloadedCoordinator.Options.ModelSource);
        Assert.Equal("Gemini OAuth/Gemini 3.8 Flash (High)", reloadedCoordinator.Options.TargetPublicModelId);
        Assert.Equal("gemini-3.8-flash", reloadedCoordinator.Options.TargetProviderModelId);
        Assert.False(reloadedCoordinator.PreferenceSavePending);
    }

    [Fact]
    public async Task Connected_save_uses_codex_oauth_native_slug_for_implicit_gateway_model()
    {
        await InitializeAsync();
        await AddModelAsync("bootstrap", "Provider/bootstrap");
        await _repository.UpsertProviderAsync(new StoredProvider(
            "oauth", "OpenAI 账号", string.Empty, string.Empty, true, 10,
            Kind: ProviderKind.CodexOAuth));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
            "oauth-luna", "oauth", "gpt-6-luna", "GPT-6 Luna",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            true, 0,
            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(
                [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.Max])));

        var bootstrapSlug = CodexModelIdAlias.ToCatalogSlug("Provider/bootstrap", "bootstrap");
        var catalog = JsonSerializer.Serialize(new
        {
            models = new[]
            {
                new { slug = bootstrapSlug, supported_reasoning_levels = new[] { new { effort = "high" } } },
                new { slug = "gpt-6-luna", supported_reasoning_levels = new[] { new { effort = "high" }, new { effort = "max" } } }
            }
        });
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(
            ProtectedKey, catalog, GatewayPort, connect: true, Choice("bootstrap", "Provider/bootstrap"));

        var oauthChoice = CodexSubagentOptions.Default with
        {
            FollowMainAgent = false,
            ModelFollowsMain = false,
            ReasoningFollowsMain = false,
            TargetExposedModelId = null,
            TargetProviderModelId = "oauth-luna",
            TargetPublicModelId = "OpenAI 账号/GPT-6 Luna",
            ReasoningEffort = "high",
            ModelSource = CodexSubagentModelSource.Gateway
        };
        await coordinator.SaveAsync(oauthChoice);

        var status = _integration.GetSubagentStatus().Inspection;
        Assert.Equal(CodexSubagentConfigStatus.Applied, status.Status);
        Assert.Equal("gpt-6-luna", status.ManagedModelSlug);
        Assert.Equal("high", status.ManagedReasoningEffort);
        Assert.Equal("oauth-luna", coordinator.Options.TargetProviderModelId);
        Assert.Contains("default_subagent_model = \"gpt-6-luna\"", File.ReadAllText(_integration.GetStatus().ConfigPath));

        var reloaded = await CreateCoordinatorAsync();
        Assert.Equal(CodexSubagentModelSource.Gateway, reloaded.Options.ModelSource);
        Assert.Equal("oauth-luna", reloaded.Options.TargetProviderModelId);
        Assert.False(reloaded.PreferenceSavePending);
    }

    [Fact]
    public void Resolve_preference_matches_implicit_direct_candidate_not_shared_exposed_row()
    {
        var snapshot = new StoredGatewaySnapshot(
            [new StoredProvider("provider", "Provider", "https://example.test", "", true, 0)],
            [new StoredProviderModel(
                "shared-model", "provider", "upstream", "Shared",
                GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                    new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
                true, 0,
                ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts([ReasoningEffort.High]))],
            [new StoredExposedModel("explicit", "explicit", "explicit", "direct", "shared-model", null, true, 0)],
            [],
            []);
        var requested = Choice(null!, "Provider/Shared") with
        {
            TargetProviderModelId = "shared-model",
            TargetPublicModelId = "Provider/Shared",
        };

        var resolved = CodexSubagentConfigurationCoordinator.ResolvePreference(requested, snapshot);

        Assert.Null(resolved.TargetExposedModelId);
        Assert.Equal("shared-model", resolved.TargetProviderModelId);
        Assert.Equal("Provider/Shared", resolved.TargetPublicModelId);
    }

    [Fact]
    public void Resolve_preference_matches_explicit_stable_id_before_shared_provider_id()
    {
        var snapshot = new StoredGatewaySnapshot(
            [new StoredProvider("provider", "Provider", "https://example.test", "", true, 0)],
            [new StoredProviderModel(
                "shared-model", "provider", "upstream", "Shared",
                GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                    new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
                true, 0,
                ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts([ReasoningEffort.High]))],
            [new StoredExposedModel("explicit", "explicit", "explicit", "direct", "shared-model", null, true, 0)],
            [],
            []);
        var requested = Choice("explicit", "explicit") with { TargetProviderModelId = "shared-model" };

        var resolved = CodexSubagentConfigurationCoordinator.ResolvePreference(requested, snapshot);

        Assert.Equal("explicit", resolved.TargetExposedModelId);
        Assert.Equal("shared-model", resolved.TargetProviderModelId);
    }

    [Fact]
    public async Task Connect_applies_main_integration_and_subagent_choice_in_same_config()
    {
        await InitializeAsync();
        await AddModelAsync("model-flash", "vendor/flash");
        var coordinator = await CreateCoordinatorAsync();

        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-flash", "vendor/flash"), GatewayPort, connect: true, Choice("model-flash", "vendor/flash"));

        var config = File.ReadAllText(_integration.GetStatus().ConfigPath);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(config));
        Assert.Equal(CodexSubagentConfigStatus.Applied, CodexSubagentConfigEditor.Inspect(config).Status);
        Assert.Equal(CodexModelIdAlias.ToStableSlug("model-flash"), CodexSubagentConfigEditor.Inspect(config).ManagedModelSlug);
        Assert.True(coordinator.Options.Enabled);
        Assert.NotNull(coordinator.Options.LastAppliedAt);
    }

    [Fact]
    public async Task Offline_native_save_writes_first_party_agents_table_and_three_modes_restore()
    {
        await InitializeAsync();
        var coordinator = await CreateCoordinatorAsync();
        const string original = "model = \"gpt-6-luna\"\n[agents]\nmax_concurrency = 4\n";
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(_profile).FullName, "config.toml"), original);

        await coordinator.SaveAsync(NativeChoice("gpt-6-luna", "medium"));
        var status = _integration.GetSubagentStatus().Inspection;
        Assert.Equal(CodexSubagentConfigStatus.Applied, status.Status);
        Assert.Equal("gpt-6-luna", status.ManagedModelSlug);
        Assert.Equal("medium", status.ManagedReasoningEffort);

        await coordinator.SaveAsync(NativeChoice(null, "high") with { ModelFollowsMain = true });
        status = _integration.GetSubagentStatus().Inspection;
        Assert.True(status.ModelFollowsMain);
        Assert.False(status.ReasoningFollowsMain);
        Assert.Equal("high", status.ManagedReasoningEffort);

        await coordinator.SaveAsync(CodexSubagentOptions.Default);
        status = _integration.GetSubagentStatus().Inspection;
        Assert.True(status.ModelFollowsMain);
        Assert.True(status.ReasoningFollowsMain);

        _integration.RestoreSubagent();
        Assert.Equal(original, File.ReadAllText(Path.Combine(_profile, "config.toml")));
    }

    [Fact]
    public async Task Refresh_uses_saved_subagent_preference_and_updated_catalog_slug()
    {
        await InitializeAsync();
        await AddModelAsync("model-flash", "vendor/flash");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-flash", "vendor/flash"), GatewayPort, connect: true, Choice("model-flash", "vendor/flash"));
        var changedCatalog = Catalog("model-flash", "vendor/flash-renamed");
        await UpdateModelAsync("model-flash", "vendor/flash-renamed");

        await coordinator.ApplyIntegrationAsync(ProtectedKey, changedCatalog, GatewayPort, connect: false);

        var inspection = _integration.GetSubagentStatus().Inspection;
        Assert.Equal(CodexSubagentConfigStatus.Applied, inspection.Status);
        Assert.Equal(CodexModelIdAlias.ToStableSlug("model-flash"), inspection.ManagedModelSlug);
        Assert.Equal("vendor/flash-renamed", coordinator.Options.TargetPublicModelId);
    }

    [Fact]
    public async Task Restore_keeps_preference_but_clears_applied_and_verified_state_then_reconnects_from_choice()
    {
        await InitializeAsync();
        await AddModelAsync("model-flash", "vendor/flash");
        Directory.CreateDirectory(_profile);
        await File.WriteAllTextAsync(Path.Combine(_profile, "config.toml"), OriginalConfig);
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-flash", "vendor/flash"), GatewayPort, connect: true, Choice("model-flash", "vendor/flash"));
        var beforeRestore = coordinator.Options;

        await coordinator.RestoreAsync();

        Assert.Equal(beforeRestore.TargetExposedModelId, coordinator.Options.TargetExposedModelId);
        Assert.Equal(beforeRestore.TargetPublicModelId, coordinator.Options.TargetPublicModelId);
        Assert.False(coordinator.Options.Enabled);
        Assert.Null(coordinator.Options.LastAppliedAt);
        Assert.Null(coordinator.Options.LastVerifiedAt);
        Assert.Equal(OriginalConfig, File.ReadAllText(Path.Combine(_profile, "config.toml")));

        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-flash", "vendor/flash"), GatewayPort, connect: true);
        Assert.True(coordinator.Options.Enabled);
        Assert.Equal(CodexModelIdAlias.ToStableSlug("model-flash"), _integration.GetSubagentStatus().Inspection.ManagedModelSlug);
    }

    [Fact]
    public async Task Stable_exposed_id_survives_public_id_rename_and_still_applies()
    {
        await InitializeAsync();
        await AddModelAsync("stable/flash", "vendor/flash");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("stable/flash", "vendor/flash"), GatewayPort, connect: true, Choice("stable/flash", "vendor/flash"));
        await UpdateModelAsync("stable/flash", "vendor/flash-v2");

        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("stable/flash", "vendor/flash-v2"), GatewayPort, connect: false);

        Assert.Equal("stable/flash", coordinator.Options.TargetExposedModelId);
        Assert.Equal("vendor/flash-v2", coordinator.Options.TargetPublicModelId);
        Assert.Equal(CodexModelIdAlias.ToStableSlug("stable/flash"), _integration.GetSubagentStatus().Inspection.ManagedModelSlug);
    }

    [Fact]
    public async Task Legacy_double_public_id_is_resolved_and_migrated_to_stable_id()
    {
        await InitializeAsync();
        await AddModelAsync("stable/flash", "vendor/flash");
        var legacy = Choice("vendor/flash", "vendor/flash");
        await _repository.SetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, JsonSerializer.Serialize(legacy));
        var coordinator = await CreateCoordinatorAsync();

        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("stable/flash", "vendor/flash"), GatewayPort, connect: true);

        Assert.Equal("stable/flash", coordinator.Options.TargetExposedModelId);
        Assert.Equal("vendor/flash", coordinator.Options.TargetPublicModelId);
        Assert.Equal(CodexModelIdAlias.ToStableSlug("stable/flash"), _integration.GetSubagentStatus().Inspection.ManagedModelSlug);
    }

    [Fact]
    public async Task Deleted_stable_model_does_not_bind_a_new_model_with_same_public_id()
    {
        await InitializeAsync();
        await AddModelAsync("old-id", "vendor/flash");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("old-id", "vendor/flash"), GatewayPort, connect: true, Choice("old-id", "vendor/flash"));
        await _repository.DeleteExposedModelAsync("old-id");
        await AddModelAsync("replacement-id", "vendor/flash");

        var before = File.ReadAllText(_integration.GetStatus().ConfigPath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ApplyIntegrationAsync(
            ProtectedKey, Catalog("replacement-id", "vendor/flash"), GatewayPort, connect: false));
        Assert.Equal(before, File.ReadAllText(_integration.GetStatus().ConfigPath));
    }

    [Fact]
    public async Task Missing_or_disabled_model_is_rejected_without_config_write()
    {
        await InitializeAsync();
        await AddModelAsync("disabled-id", "vendor/disabled", enabled: false);
        var coordinator = await CreateCoordinatorAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveAsync(Choice("disabled-id", "vendor/disabled")));
        Assert.False(Directory.Exists(_profile));
    }

    [Fact]
    public async Task Corrupt_preferences_are_preserved_while_restore_recovers_original_config()
    {
        await InitializeAsync();
        await File.WriteAllTextAsync(Path.Combine(EnsureProfile(), "config.toml"), OriginalConfig);
        _integration.Apply(ProtectedKey, Catalog("model-flash", "vendor/flash"), GatewayPort);
        const string corrupt = "{not-json";
        await _repository.SetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey, corrupt);
        var coordinator = await CreateCoordinatorAsync();
        Assert.False(coordinator.IsLoaded);

        await Assert.ThrowsAsync<CodexSubagentPreferenceSaveException>(() => coordinator.RestoreAsync());

        Assert.Equal(OriginalConfig, File.ReadAllText(Path.Combine(_profile, "config.toml")));
        Assert.Equal(corrupt, await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey));
    }

    [Fact]
    public async Task Metadata_save_failure_keeps_file_choice_visible_and_blocks_stale_refresh_after_restart()
    {
        await InitializeAsync();
        await AddModelAsync("model-a", "vendor/a");
        await AddModelAsync("model-b", "vendor/b");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-a", "vendor/a"), GatewayPort, connect: true, Choice("model-a", "vendor/a"));
        var failing = CreateFailingWriteProxy(_repository);
        var failingCoordinator = new CodexSubagentConfigurationCoordinator(_integration, failing);
        await failingCoordinator.LoadAsync();

        var exception = await Assert.ThrowsAsync<CodexSubagentPreferenceSaveException>(() => failingCoordinator.ApplyIntegrationAsync(
            ProtectedKey, Catalog("model-b", "vendor/b"), GatewayPort, connect: false, Choice("model-b", "vendor/b")));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.True(failingCoordinator.PreferenceSavePending);
        Assert.Equal(CodexModelIdAlias.ToStableSlug("model-b"), _integration.GetSubagentStatus().Inspection.ManagedModelSlug);

        var afterRestart = await CreateCoordinatorAsync();
        Assert.True(afterRestart.PreferenceSavePending);
        Assert.Equal("model-b", afterRestart.Options.TargetExposedModelId);
        Assert.Equal("vendor/b", afterRestart.Options.TargetPublicModelId);
        Assert.Equal(CodexSubagentModelSource.Gateway, afterRestart.Options.ModelSource);
        Assert.Equal("high", afterRestart.Options.ReasoningEffort);
        var fileBeforeRefresh = File.ReadAllText(_integration.GetStatus().ConfigPath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => afterRestart.ApplyIntegrationAsync(
            ProtectedKey, Catalog("model-a", "vendor/a"), GatewayPort, connect: false));
        Assert.Equal(fileBeforeRefresh, File.ReadAllText(_integration.GetStatus().ConfigPath));
        Assert.True(afterRestart.PreferenceSavePending);
    }

    [Fact]
    public async Task Connected_save_persists_gateway_selection_for_restore()
    {
        await InitializeAsync();
        await File.WriteAllTextAsync(Path.Combine(EnsureProfile(), "config.toml"), OriginalConfig);
        await AddModelAsync("model-a", "vendor/a");
        await AddModelAsync("model-b", "vendor/b");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(
            ProtectedKey,
            Catalog("model-a", "vendor/a", "model-b", "vendor/b"),
            GatewayPort,
            connect: true,
            Choice("model-a", "vendor/a"));

        await coordinator.SaveAsync(Choice("model-b", "vendor/b"));

        var savedJson = await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        var saved = JsonSerializer.Deserialize<CodexSubagentOptions>(savedJson!);
        Assert.NotNull(saved);
        Assert.True(saved.Enabled);
        Assert.Equal("model-b", saved.TargetExposedModelId);
        Assert.Equal("vendor/b", saved.TargetPublicModelId);
        Assert.Equal("high", saved.ReasoningEffort);
        Assert.Equal(CodexSubagentModelSource.Gateway, saved.ModelSource);

        await coordinator.RestoreAsync();

        Assert.False(coordinator.Options.Enabled);
        Assert.Equal("model-b", coordinator.Options.TargetExposedModelId);
        Assert.Equal("vendor/b", coordinator.Options.TargetPublicModelId);
        Assert.Equal("high", coordinator.Options.ReasoningEffort);
        Assert.Equal(CodexSubagentModelSource.Gateway, coordinator.Options.ModelSource);
        Assert.Equal(OriginalConfig, File.ReadAllText(Path.Combine(_profile, "config.toml")));
    }

    [Fact]
    public async Task Catalog_refresh_rejects_removed_reasoning_effort_without_changing_files_or_preference()
    {
        await InitializeAsync();
        await AddModelAsync("model-a", "vendor/a");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-a", "vendor/a"), GatewayPort,
            connect: true, Choice("model-a", "vendor/a"));
        var status = _integration.GetStatus();
        var beforeConfig = File.ReadAllText(status.ConfigPath);
        var beforeCatalog = File.ReadAllText(status.CatalogPath);
        var beforePreference = await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        var restrictedCatalog = JsonSerializer.Serialize(new
        {
            models = new[] { new { slug = CodexModelIdAlias.ToStableSlug("model-a"),
                supported_reasoning_levels = new[] { new { effort = "low" } } } }
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ApplyIntegrationAsync(
            ProtectedKey, restrictedCatalog, GatewayPort, connect: false));

        Assert.Equal(beforeConfig, File.ReadAllText(status.ConfigPath));
        Assert.Equal(beforeCatalog, File.ReadAllText(status.CatalogPath));
        Assert.Equal(beforePreference, await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey));
    }

    [Fact]
    public async Task Connected_save_rejects_explicit_effort_when_catalog_disables_reasoning()
    {
        await InitializeAsync();
        await AddModelAsync("model-a", "vendor/a");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-a", "vendor/a"), GatewayPort,
            connect: true, Choice("model-a", "vendor/a"));
        var status = _integration.GetStatus();
        var before = File.ReadAllText(status.ConfigPath);
        File.WriteAllText(status.CatalogPath, JsonSerializer.Serialize(new
        {
            models = new[] { new { slug = CodexModelIdAlias.ToStableSlug("model-a"), supported_reasoning_levels = Array.Empty<object>() } }
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveAsync(Choice("model-a", "vendor/a")));

        Assert.Equal(before, File.ReadAllText(status.ConfigPath));
        await coordinator.SaveAsync(Choice("model-a", "vendor/a") with { ReasoningEffort = null });
        Assert.Null(_integration.GetSubagentStatus().Inspection.ManagedReasoningEffort);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Mode_sync_keeps_committed_files_despite_preference_or_view_failure(
        bool failPreferenceWrite, bool failRefresh)
    {
        await InitializeAsync();
        await AddModelAsync("model-a", "vendor/a");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-a", "vendor/a"), GatewayPort,
            connect: true, Choice("model-a", "vendor/a"));
        if (failPreferenceWrite)
        {
            coordinator = new CodexSubagentConfigurationCoordinator(_integration, CreateFailingWriteProxy(_repository));
            await coordinator.LoadAsync();
        }
        var updatedCatalog = Catalog("model-a", "vendor/a", "model-b", "vendor/b");
        var refreshes = 0;
        var sync = await coordinator.ApplyIntegrationAndRefreshAsync(
            ProtectedKey, updatedCatalog, GatewayPort, connect: false, requested: null, refresh: () =>
            {
                refreshes++;
                return failRefresh ? Task.FromException(new IOException("fixture refresh")) : Task.CompletedTask;
            });

        Assert.Equal(1, refreshes);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(updatedCatalog),
            JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(_integration.GetStatus().CatalogPath))));
        Assert.True(sync.Outcome.WasCatalogApplied());
        Assert.Equal(failPreferenceWrite || failRefresh
            ? CodexCatalogSyncOutcome.AppliedWithWarning
            : CodexCatalogSyncOutcome.SynchronizedAwaitingRestart, sync.Outcome);
        Assert.Equal(failPreferenceWrite, coordinator.PreferenceSavePending);
        if (failPreferenceWrite) Assert.IsType<CodexSubagentPreferenceSaveException>(sync.Warning);
        else if (failRefresh) Assert.IsType<IOException>(sync.Warning);
        else Assert.Null(sync.Warning);
    }

    [Fact]
    public async Task Mode_sync_failure_before_commit_does_not_refresh_or_claim_catalog_was_applied()
    {
        await InitializeAsync();
        await AddModelAsync("model-a", "vendor/a");
        var coordinator = await CreateCoordinatorAsync();
        var original = Catalog("model-a", "vendor/a");
        await coordinator.ApplyIntegrationAsync(ProtectedKey, original, GatewayPort, connect: true, Choice("model-a", "vendor/a"));
        var before = File.ReadAllText(_integration.GetStatus().CatalogPath);
        var refreshed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ApplyIntegrationAndRefreshAsync(
            ProtectedKey, Catalog("model-b", "vendor/b"), GatewayPort, connect: false, requested: null,
            refresh: () => { refreshed = true; return Task.CompletedTask; }));
        Assert.False(refreshed);
        Assert.Equal(before, File.ReadAllText(_integration.GetStatus().CatalogPath));
        Assert.False(CodexCatalogSyncOutcome.Failed.WasCatalogApplied());
    }

    [Fact]
    public async Task Statistics_switch_proposes_follow_main_without_writing_until_confirmed_sync()
    {
        await InitializeAsync();
        await AddModelAsync("model-a", "vendor/a");
        var coordinator = await CreateCoordinatorAsync();
        var original = Catalog("model-a", "vendor/a");
        await coordinator.ApplyIntegrationAsync(ProtectedKey, original, GatewayPort, connect: true, Choice("model-a", "vendor/a"));
        var before = File.ReadAllText(_integration.GetStatus().ConfigPath);
        var oldPreference = await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);

        var proposal = Assert.IsType<CodexSubagentOptions>(await coordinator.PrepareStatisticsModeSwitchAsync());

        Assert.True(proposal.EffectiveModelFollowsMain);
        Assert.True(proposal.EffectiveReasoningFollowsMain);
        Assert.Null(proposal.TargetExposedModelId);
        Assert.Null(proposal.TargetProviderModelId);
        Assert.Null(proposal.TargetPublicModelId);
        Assert.Null(proposal.ReasoningEffort);
        Assert.Equal("vendor/a", coordinator.Options.TargetPublicModelId);
        Assert.Equal(before, File.ReadAllText(_integration.GetStatus().ConfigPath));
        Assert.Equal(oldPreference, await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey));
        Assert.NotEqual("statistics", await _repository.GetAppSettingAsync(CodexConnectionModeSettings.SettingKey));

        await _repository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        var sync = await coordinator.ApplyIntegrationAndRefreshAsync(
            ProtectedKey, Catalog("model-b", "gpt-fixture"), GatewayPort, connect: false, requested: proposal,
            refresh: () => Task.CompletedTask);
        Assert.True(sync.Outcome.WasCatalogApplied());
        Assert.True(_integration.GetSubagentStatus().Inspection.IsFollowingMain);
        Assert.True(coordinator.Options.EffectiveModelFollowsMain);
        Assert.Null(await coordinator.PrepareStatisticsModeSwitchAsync());
    }

    [Fact]
    public async Task Statistics_switch_does_not_prompt_for_native_model_choice()
    {
        await InitializeAsync();
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.SaveAsync(NativeChoice("gpt-fixture", null));
        Assert.Null(await coordinator.PrepareStatisticsModeSwitchAsync());
    }

    [Fact]
    public async Task Statistics_custom_choice_uses_exact_usable_account_and_rechecks_before_writing()
    {
        await InitializeAsync();
        await AddModelAsync("public-row", "gpt-fixture");
        var oauth = new SqliteOAuthCredentialRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var account = new OAuthAccount("z", "z", OAuthProviderKind.Codex, "test", null, null,
            true, OAuthAccountState.Ready, expires, null, null, null, null, null, "{}");
        foreach (var id in new[] { "a", "z" })
        {
            await _repository.UpsertProviderAsync(new StoredProvider(id, id, "", "", id == "z", 0, Kind: ProviderKind.CodexOAuth));
            await _repository.UpsertProviderModelAsync(new StoredProviderModel(
                "model-" + id, id, "gpt-fixture", "GPT Fixture", "{}", false, 0));
        }
        await oauth.SaveAsync(account, new OAuthCredential("z", new OAuthSecretProtector().Protect("fixture-only"),
            null, null, "Bearer", expires, null, 1));
        await _repository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        var coordinator = new CodexSubagentConfigurationCoordinator(_integration, _repository, async snapshot =>
        {
            var approved = await CodexStatisticsCatalog.GetUsableModelsAsync(snapshot, oauth);
            return CodexSubagentModelCatalog.FromStatistics(snapshot,
                approved.Select(entry => (entry.ProviderId, entry.ProviderModelId, entry.Slug, entry.DisplayName)));
        });
        await coordinator.LoadAsync();
        var candidate = Assert.Single((await coordinator.StatisticsCandidatesAsync(await _repository.LoadAsync()))!);
        Assert.Equal("model-z", candidate.ProviderModelId);
        Assert.StartsWith("llmgw_stats_", candidate.CatalogSlug);
        var choice = Choice("public-row", "gpt-fixture") with
        {
            TargetExposedModelId = null, TargetProviderModelId = candidate.ProviderModelId,
            TargetPublicModelId = candidate.CatalogSlug, ReasoningEffort = null
        };
        var catalog = JsonSerializer.Serialize(new { models = new[] { new { slug = candidate.CatalogSlug } } });
        await coordinator.ApplyIntegrationAsync(ProtectedKey, catalog, GatewayPort, connect: true, choice);
        Assert.Equal(candidate.CatalogSlug, _integration.GetSubagentStatus().Inspection.ManagedModelSlug);
        await coordinator.LoadAsync();
        Assert.Equal("model-z", coordinator.Options.TargetProviderModelId);
        Assert.Null(await coordinator.PrepareStatisticsModeSwitchAsync());
        await coordinator.SaveAsync(choice);
        var before = File.ReadAllText(_integration.GetStatus().ConfigPath);
        var preference = await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveAsync(Choice("public-row", "gpt-fixture")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveAsync(choice with { TargetPublicModelId = "gpt-fixture" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ApplyIntegrationAsync(
            ProtectedKey, Catalog("public-row", "gpt-fixture"), GatewayPort, connect: false, choice));
        await _repository.UpsertProviderAsync(new StoredProvider("z", "z", "", "", false, 0, Kind: ProviderKind.CodexOAuth));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveAsync(choice));
        await coordinator.LoadAsync();
        Assert.Equal("model-z", coordinator.Options.TargetProviderModelId);
        Assert.Equal(before, File.ReadAllText(_integration.GetStatus().ConfigPath));
        Assert.Equal(preference, await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey));
    }

    [Fact]
    public async Task Statistics_missing_projection_cannot_save_a_previously_valid_external_choice()
    {
        await InitializeAsync();
        await AddModelAsync("model-a", "vendor/a");
        var coordinator = await CreateCoordinatorAsync();
        var choice = Choice("model-a", "vendor/a");
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-a", "vendor/a"), GatewayPort, connect: true, choice);
        await _repository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        await coordinator.LoadAsync();
        Assert.Equal("model-a", coordinator.Options.TargetExposedModelId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveAsync(choice));
        await _repository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "external");
        await coordinator.SaveAsync(choice);
    }

    private async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        await _repository.InitializeAsync();
    }

    private async Task<CodexSubagentConfigurationCoordinator> CreateCoordinatorAsync()
    {
        var coordinator = new CodexSubagentConfigurationCoordinator(_integration, _repository);
        await coordinator.LoadAsync();
        return coordinator;
    }

    private async Task AddModelAsync(string id, string publicModelId, bool enabled = true)
    {
        await _repository.UpsertProviderAsync(new StoredProvider(
            "provider", "Provider", "https://example.test/v1", new WindowsDpapiSecretProtector().Protect("fixture-key"), enabled, 0));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
            "provider-model", "provider", "upstream-model", "Provider Model",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            enabled, 0,
            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(
                [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High])));
        await _repository.UpsertExposedModelAsync(new StoredExposedModel(
            id, publicModelId, publicModelId, "direct", "provider-model", null, enabled, 0));
    }

    private Task UpdateModelAsync(string id, string publicModelId) =>
        AddModelAsync(id, publicModelId);

    private string EnsureProfile()
    {
        Directory.CreateDirectory(_profile);
        return _profile;
    }

    private static CodexSubagentOptions Choice(string exposedId, string publicId) => CodexSubagentOptions.Default with
    {
        FollowMainAgent = false,
        ModelFollowsMain = false,
        ReasoningFollowsMain = false,
        TargetExposedModelId = exposedId,
        TargetPublicModelId = publicId,
        ReasoningEffort = "high",
        ModelSource = CodexSubagentModelSource.Gateway
    };

    private static CodexSubagentOptions NativeChoice(string? model, string? effort) => CodexSubagentOptions.Default with
    {
        FollowMainAgent = false,
        ModelFollowsMain = model is null,
        ReasoningFollowsMain = effort is null,
        TargetExposedModelId = null,
        TargetPublicModelId = model,
        ReasoningEffort = effort,
        ModelSource = CodexSubagentModelSource.Native,
    };

    private static string Catalog(string exposedId, string publicId)
    {
        var slug = CodexModelIdAlias.ToCatalogSlug(publicId, exposedId);
        return JsonSerializer.Serialize(new { models = new[] { new { slug, display_name = publicId } } });
    }

    private static string Catalog(
        string firstExposedId, string firstPublicId,
        string secondExposedId, string secondPublicId)
    {
        var first = CodexModelIdAlias.ToCatalogSlug(firstPublicId, firstExposedId);
        var second = CodexModelIdAlias.ToCatalogSlug(secondPublicId, secondExposedId);
        return JsonSerializer.Serialize(new
        {
            models = new[]
            {
                new { slug = first, display_name = firstPublicId },
                new { slug = second, display_name = secondPublicId }
            }
        });
    }

    private static IStoredGatewayConfigurationRepository CreateFailingWriteProxy(IStoredGatewayConfigurationRepository inner)
    {
        var proxy = DispatchProxy.Create<IStoredGatewayConfigurationRepository, FailSettingWriteProxy>();
        ((FailSettingWriteProxy)(object)proxy).Inner = inner;
        return proxy;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    public class FailSettingWriteProxy : DispatchProxy
    {
        public IStoredGatewayConfigurationRepository Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IStoredGatewayConfigurationRepository.SetAppSettingAsync) &&
                args is { Length: > 0 } && Equals(args[0], CodexSubagentSettingKeys.ConfigurationKey))
                return Task.FromException(new InvalidOperationException("Injected preference metadata write failure."));
            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                throw exception.InnerException;
            }
        }
    }

    [Fact]
    public async Task Native_subagent_custom_model_and_effort_preserved_across_save_and_reload()
    {
        await InitializeAsync();
        var coordinator = await CreateCoordinatorAsync();

        var choice = new CodexSubagentOptions(
            Revision: 1,
            Enabled: true,
            FollowMainAgent: false,
            TargetExposedModelId: null,
            TargetProviderModelId: null,
            TargetPublicModelId: "gpt-6-luna",
            ReasoningEffort: "high",
            LastAppliedAt: null,
            LastVerifiedAt: null,
            ModelFollowsMain: false,
            ReasoningFollowsMain: false,
            ModelSource: CodexSubagentModelSource.Native,
            NativeModelSlug: "gpt-6-luna",
            NativeReasoningEffort: "high");

        await coordinator.SaveAsync(choice);

        var loaded = await CreateCoordinatorAsync();
        Assert.False(loaded.Options.EffectiveModelFollowsMain);
        Assert.False(loaded.Options.EffectiveReasoningFollowsMain);
        Assert.Equal("gpt-6-luna", loaded.Options.NativeModelSlug);
        Assert.Equal("high", loaded.Options.NativeReasoningEffort);
        Assert.Equal("gpt-6-luna", loaded.Options.TargetPublicModelId);
        Assert.Equal("high", loaded.Options.ReasoningEffort);
    }
}
