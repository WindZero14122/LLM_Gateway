using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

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
    public async Task Offline_save_persists_disabled_preference_without_touching_codex_profile()
    {
        await InitializeAsync();
        await AddModelAsync("model-flash", "vendor/flash");
        var coordinator = await CreateCoordinatorAsync();

        await coordinator.SaveAsync(Choice("model-flash", "vendor/flash"));

        Assert.False(coordinator.Options.Enabled);
        Assert.Null(coordinator.Options.LastAppliedAt);
        Assert.Null(coordinator.Options.LastVerifiedAt);
        Assert.False(Directory.Exists(_profile));
        Assert.NotNull(await _repository.GetAppSettingAsync(CodexSubagentSettingKeys.ConfigurationKey));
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
    public async Task Refresh_uses_saved_subagent_preference_and_updated_catalog_slug()
    {
        await InitializeAsync();
        await AddModelAsync("model-flash", "vendor/flash");
        var coordinator = await CreateCoordinatorAsync();
        await coordinator.SaveAsync(Choice("model-flash", "vendor/flash"));
        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("model-flash", "vendor/flash"), GatewayPort, connect: true);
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
        await coordinator.SaveAsync(Choice("stable/flash", "vendor/flash"));
        await UpdateModelAsync("stable/flash", "vendor/flash-v2");

        await coordinator.ApplyIntegrationAsync(ProtectedKey, Catalog("stable/flash", "vendor/flash-v2"), GatewayPort, connect: true);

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
        await coordinator.SaveAsync(Choice("old-id", "vendor/flash"));
        await _repository.DeleteExposedModelAsync("old-id");
        await AddModelAsync("replacement-id", "vendor/flash");

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ApplyIntegrationAsync(
            ProtectedKey, Catalog("replacement-id", "vendor/flash"), GatewayPort, connect: true));

        Assert.False(Directory.Exists(_profile));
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
        var fileBeforeRefresh = File.ReadAllText(_integration.GetStatus().ConfigPath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => afterRestart.ApplyIntegrationAsync(
            ProtectedKey, Catalog("model-a", "vendor/a"), GatewayPort, connect: false));
        Assert.Equal(fileBeforeRefresh, File.ReadAllText(_integration.GetStatus().ConfigPath));

        await afterRestart.SaveAsync(Choice("model-b", "vendor/b"));
        Assert.False(afterRestart.PreferenceSavePending);
        Assert.Equal("model-b", afterRestart.Options.TargetExposedModelId);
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
        TargetExposedModelId = exposedId,
        TargetPublicModelId = publicId,
        ReasoningEffort = "high"
    };

    private static string Catalog(string exposedId, string publicId)
    {
        var slug = CodexModelIdAlias.ToCatalogSlug(publicId, exposedId);
        return JsonSerializer.Serialize(new { models = new[] { new { slug, display_name = publicId } } });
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
}
