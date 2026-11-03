using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class ProviderReorderPersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(ProviderReorderPersistenceTests), Guid.NewGuid().ToString("N"));
    private readonly SqliteGatewayConfigurationRepository _repository;
    private readonly LocalAppDataDirectoryProvider _directories;

    public ProviderReorderPersistenceTests()
    {
        _directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        _repository = new(_directories);
    }

    [Fact]
    public async Task Provider_reorder_preserves_credentials_and_records_placeholder_positions()
    {
        await _repository.InitializeAsync();
        await _repository.UpsertProviderAsync(new StoredProvider("p1", "One", "https://example.com/v1", "dpapi:v1:a2V5", true, 0));
        await _repository.UpsertProviderAsync(new StoredProvider("p2", "Two", "https://example.com/v1", "dpapi:v1:a2V5", true, 10));
        // Legacy empty credentials can exist in an imported or incompletely configured store.
        await using (var connection = new SqliteConnection($"Data Source={_directories.GetFilePath("gateway.db")}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE providers SET ProtectedApiKey = '' WHERE Id = 'p1'";
            await command.ExecuteNonQueryAsync();
        }

        await _repository.ReorderProviderCardsAsync(["p2", "provider-builtin-opencode-go", "p1"], ["p1", "p2"]);

        var snapshot = await _repository.LoadAsync();
        Assert.Equal(new[] { "p2", "p1" }, snapshot.Providers.Select(p => p.Id));
        Assert.Equal("", snapshot.Providers.Single(p => p.Id == "p1").ProtectedApiKey);
        Assert.Equal("dpapi:v1:a2V5", snapshot.Providers.Single(p => p.Id == "p2").ProtectedApiKey);
        Assert.Contains("provider-builtin-opencode-go", await _repository.GetAppSettingAsync(SqliteGatewayConfigurationRepository.ProviderCardOrderSettingKey));
        await Assert.ThrowsAsync<ArgumentException>(() => _repository.ReorderProviderCardsAsync(["p1", "P1"], ["p1", "p2"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.ReorderProviderCardsAsync(["p1"], ["p1"]));
        Assert.Equal(new[] { "p2", "p1" }, (await _repository.LoadAsync()).Providers.Select(p => p.Id));
    }

    [Fact]
    public async Task Model_reorder_is_atomic_and_rejects_a_stale_or_cross_provider_order()
    {
        await _repository.InitializeAsync();
        await _repository.UpsertProviderAsync(new StoredProvider("p", "Provider", "https://example.com/v1", "dpapi:v1:a2V5", true, 0));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel("a", "p", "up-a", "A", "{}", true, 0));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel("b", "p", "up-b", "B", "{}", true, 10));
        await _repository.ReorderProviderModelsAsync("p", ["b", "a"]);
        Assert.Equal(new[] { "b", "a" }, (await _repository.LoadAsync()).ProviderModels.Select(m => m.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.ReorderProviderModelsAsync("p", ["b", "missing"]));
        Assert.Equal(new[] { "b", "a" }, (await _repository.LoadAsync()).ProviderModels.Select(m => m.Id));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
