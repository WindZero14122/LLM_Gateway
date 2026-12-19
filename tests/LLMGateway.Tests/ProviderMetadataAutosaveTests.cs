using Microsoft.EntityFrameworkCore;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class ProviderMetadataAutosaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
    private const string KeyEnvelope = "dpapi:v1:AA=="; // Structural synthetic fixture only; never decrypted.
    private const string Endpoint = "https://provider.example/v1";

    private LocalAppDataDirectoryProvider Directories => new("GatewayData", _root);

    private async Task<SqliteGatewayConfigurationRepository> OpenAsync()
    {
        var repository = new SqliteGatewayConfigurationRepository(Directories);
        await repository.InitializeAsync();
        return repository;
    }

    [Fact]
    public async Task Blank_system_one_shell_keeps_its_transport_and_stays_keyless()
    {
        var repository = await OpenAsync();
        await repository.UpsertProviderAsync(new("shell", "Unconfigured", "", "", true, 0, Protocol: UpstreamProtocol.SystemOne));
        var before = Assert.Single((await repository.LoadAsync()).Providers);

        var saved = await repository.SaveProviderMetadataAsync(before, new(" Draft ", before.Enabled, 4, 72));
        Assert.Equal(before with { Name = "Draft", TestConcurrency = 4, TimeoutSeconds = 72 }, saved);
        Assert.Equal(saved, Assert.Single((await repository.LoadAsync()).Providers));
        var dispatch = await repository.GetProviderCredentialForDispatchAsync(saved.Id, null);
        Assert.Null(dispatch?.Credential);
    }

    [Fact]
    public async Task Metadata_save_keeps_last_endpoint_keys_routes_and_independently_updated_quota()
    {
        var repository = await OpenAsync();
        await repository.UpsertProviderAsync(new("provider", "Fixture", Endpoint, "", true, 10,
            Protocol: UpstreamProtocol.Responses, CredentialStrategy: ProviderCredentialStrategy.PrimaryBackup));
        var seed = Assert.Single((await repository.LoadAsync()).Providers);
        await repository.SaveProviderCredentialsAsync(seed.Id, seed.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
            [new("key", seed.Id, "Fixture only", KeyEnvelope, Endpoint, UpstreamProtocol.Responses, true, 0)],
            primaryCredentialId: "key", legacyKeyIsUnconfigured: true);
        await repository.UpsertProviderModelAsync(new("model", seed.Id, "raw-model", "Model", "{}", true, 0));
        await repository.UpsertExposedModelAsync(new("route", "route-model", "Route", "Direct", "model", null, true, 0));
        var before = await repository.LoadAsync();
        var provider = Assert.Single(before.Providers);
        await repository.UpdateProviderQuotaReferenceAsync(provider.Id, "{}");

        var saved = await repository.SaveProviderMetadataAsync(provider, new(provider.Name, true, 7, 144));
        var after = await repository.LoadAsync();
        Assert.Equal(provider with { TestConcurrency = 7, TimeoutSeconds = 144, QuotaReferenceJson = "{}" }, saved);
        Assert.Equal(before.ProviderCredentials!.ToArray(), after.ProviderCredentials!.ToArray());
        Assert.Equal(before.ProviderModels.ToArray(), after.ProviderModels.ToArray());
        Assert.Equal(before.ExposedModels.ToArray(), after.ExposedModels.ToArray());
        var dispatch = Assert.IsType<StoredProviderCredentialDispatchState>(
            await repository.GetProviderCredentialForDispatchAsync(provider.Id, "key"));
        Assert.Equal(Endpoint, dispatch.Provider.BaseUrl);
        Assert.Equal(Endpoint, dispatch.Credential?.BaseUrlBinding);
        Assert.Equal(KeyEnvelope, dispatch.Credential?.ProtectedApiKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_metadata_or_credential_snapshot_cannot_overwrite_newer_values(bool changeCredential)
    {
        var repository = await OpenAsync();
        await repository.UpsertProviderAsync(new("provider", "Original", Endpoint, KeyEnvelope, true, 0));
        var before = Assert.Single((await repository.LoadAsync()).Providers);
        if (changeCredential)
            await repository.UpsertProviderAsync(before with { ProtectedApiKey = "dpapi:v1:AQ==", CredentialRevision = before.CredentialRevision + 1 });
        else
            await repository.SaveProviderMetadataAsync(before, new("Concurrent", true, 8, 30));
        var concurrent = Assert.Single((await repository.LoadAsync()).Providers);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repository.SaveProviderMetadataAsync(before, new("Stale", true, 2, 86)));
        Assert.Equal(concurrent, Assert.Single((await repository.LoadAsync()).Providers));
        var recovered = await repository.SaveProviderMetadataAsync(concurrent, new(concurrent.Name, true, concurrent.TestConcurrency, 86));
        Assert.Equal(concurrent with { TimeoutSeconds = 86 }, recovered);
    }

    [Fact]
    public async Task Storage_failure_keeps_baseline_and_can_retry_identical_valid_metadata()
    {
        var repository = await OpenAsync();
        await repository.UpsertProviderAsync(new("shell", "Original", "", "", true, 0, Protocol: UpstreamProtocol.SystemOne));
        var before = Assert.Single((await repository.LoadAsync()).Providers);
        var options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(
            $"Data Source={Directories.GetFilePath("gateway.db")}").Options;
        await using var db = new GatewayDbContext(options);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fixture_reject_metadata BEFORE UPDATE OF Name ON providers
            BEGIN SELECT RAISE(ABORT, 'fixture write failure'); END;
            """);

        var draft = new ProviderEditableMetadata("Edited", true, 2, 90);
        await Assert.ThrowsAsync<DbUpdateException>(() => repository.SaveProviderMetadataAsync(before, draft));
        Assert.Equal(before, Assert.Single((await repository.LoadAsync()).Providers));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fixture_reject_metadata;");
        var saved = await repository.SaveProviderMetadataAsync(before, draft);
        Assert.Equal(before with { Name = "Edited", TestConcurrency = 2, TimeoutSeconds = 90 }, saved);
    }

    [Fact]
    public async Task Mixed_save_rejects_stale_metadata_before_credential_or_setting_changes()
    {
        var repository = await OpenAsync();
        await repository.UpsertProviderAsync(new("provider", "Original", Endpoint, KeyEnvelope, true, 0));
        var initial = await repository.LoadAsync();
        var stale = Assert.Single(initial.Providers);
        var originalCredential = Assert.Single(initial.ProviderCredentials!);
        const string replacementKey = "dpapi:v1:AQ==";
        var replacementCredential = originalCredential with { ProtectedApiKey = replacementKey };

        var concurrent = await repository.SaveProviderMetadataAsync(stale, new("Newer name", true, 8, 30));
        Assert.Equal(stale.CredentialRevision, concurrent.CredentialRevision);
        const string settingKey = "provider.network.provider";
        ProviderConfigurationSaveRequest Mixed(StoredProvider baseline) => new(
            baseline with { Enabled = false, ProtectedApiKey = replacementKey },
            ProviderId: null, ExpectedCredentialRevision: baseline.CredentialRevision,
            CredentialStrategy: ProviderCredentialStrategy.LegacySingle,
            Credentials: [replacementCredential], PrimaryCredentialId: originalCredential.Id,
            LegacyKeyIsUnconfigured: false, AppSettingKey: settingKey, AppSettingValue: "direct",
            ExpectedProvider: baseline);

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveProviderConfigurationAsync(Mixed(stale)));
        var rejected = await repository.LoadAsync();
        Assert.Equal(concurrent, Assert.Single(rejected.Providers));
        Assert.Equal(originalCredential, Assert.Single(rejected.ProviderCredentials!));
        Assert.Null(await repository.GetAppSettingAsync(settingKey));

        await repository.UpdateProviderQuotaReferenceAsync(stale.Id, "{}");
        await repository.SaveProviderConfigurationAsync(Mixed(concurrent));
        var accepted = await repository.LoadAsync();
        var saved = Assert.Single(accepted.Providers);
        Assert.Equal("Newer name", saved.Name);
        Assert.False(saved.Enabled);
        Assert.Equal(replacementKey, saved.ProtectedApiKey);
        Assert.Equal("{}", saved.QuotaReferenceJson);
        Assert.Equal(replacementKey, Assert.Single(accepted.ProviderCredentials!).ProtectedApiKey);
        Assert.Equal("direct", await repository.GetAppSettingAsync(settingKey));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Singleton_detail_save_rejects_stale_editor_with_or_without_network_setting(bool withNetwork)
    {
        var repository = await OpenAsync();
        var kind = withNetwork ? ProviderKind.CommandCodeApiKey : ProviderKind.OpenCodeZenApiKey;
        await repository.UpsertProviderAsync(new("provider", "Original", Endpoint, KeyEnvelope, true, 0, Kind: kind));
        var stale = Assert.Single((await repository.LoadAsync()).Providers);
        var concurrent = await repository.SaveProviderMetadataAsync(stale, new("Newer name", true, 8, 30));
        const string replacementKey = "dpapi:v1:AQ==";
        var settingKey = withNetwork ? "provider.network.provider" : null;
        var settingValue = withNetwork ? "direct" : null;
        Task Attempt(StoredProvider baseline) => repository.SaveExistingProviderDetailsAsync(
            baseline, baseline with { ProtectedApiKey = replacementKey, CredentialRevision = baseline.CredentialRevision + 1 },
            settingKey, settingValue);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Attempt(stale));
        Assert.Equal(concurrent, Assert.Single((await repository.LoadAsync()).Providers));
        if (withNetwork) Assert.Null(await repository.GetAppSettingAsync(settingKey!));

        await repository.UpdateProviderQuotaReferenceAsync(stale.Id, "{}");
        await Attempt(concurrent);
        var saved = Assert.Single((await repository.LoadAsync()).Providers);
        Assert.Equal("Newer name", saved.Name);
        Assert.Equal("{}", saved.QuotaReferenceJson);
        Assert.Equal(replacementKey, saved.ProtectedApiKey);
        if (withNetwork) Assert.Equal("direct", await repository.GetAppSettingAsync(settingKey!));
    }

    [Fact]
    public async Task Freshly_added_template_can_be_renamed_using_its_persisted_editor_snapshot()
    {
        var repository = await OpenAsync();
        var template = LLMGateway.App.BuiltInProviderCatalog.AddTemplates.Single(row => row.Kind == ProviderKind.OpenCodeGoApiKey);
        var seed = template.CreateUnlinked("provider-new", 0, KeyEnvelope);
        Assert.Null(seed.PrimaryCredentialId);
        await repository.UpsertProviderAsync(seed);

        var persisted = Assert.Single((await repository.LoadAsync()).Providers, row => row.Id == seed.Id);
        Assert.False(string.IsNullOrWhiteSpace(persisted.PrimaryCredentialId));
        var saved = await repository.SaveProviderMetadataAsync(persisted, new("Renamed immediately", true, 20, 30));
        Assert.Equal(persisted with { Name = "Renamed immediately" }, saved);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var root = Path.GetFullPath(_root);
        var expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "LLMGateway.Tests"));
        if (string.Equals(Path.GetDirectoryName(root), expectedParent, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(Path.GetFileName(root), "N", out _) && Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
