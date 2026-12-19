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
