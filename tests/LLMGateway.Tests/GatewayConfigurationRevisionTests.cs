using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class GatewayConfigurationRevisionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gateway-revision-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task IndependentContextsCommitMonotonicallyWithoutLosingRevisions()
    {
        var (directories, store, options) = await OpenAsync();
        var baseline = await store.ReadSavedRevisionAsync();
        Assert.True(baseline >= 0);
        using var start = new Barrier(2);
        Task SaveAsync(string id) => Task.Run(async () =>
        {
            await using var db = new GatewayDbContext(options);
            db.Providers.Add(new ProviderRow { Id = id, BaseUrl = "https://example.invalid" });
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            await db.SaveChangesAsync();
        });

        await Task.WhenAll(SaveAsync("first"), SaveAsync("second"));
        var independentlyOpenedStore = new GatewayConfigurationRevisionStore(directories);
        Assert.Equal(baseline + 2, await independentlyOpenedStore.ReadSavedRevisionAsync());
    }

    [Fact]
    public async Task RollbackLeavesTheSavedRevisionUnchanged()
    {
        var (_, store, options) = await OpenAsync();
        var baseline = await store.ReadSavedRevisionAsync();

        await using var db = new GatewayDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.AppSettings.Add(new AppSettingRow { Key = "Mcp.Enabled", Value = "false", UpdatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 1, await db.Database.SqlQueryRaw<long>(
            """SELECT SavedRevision AS "Value" FROM gateway_configuration_revision WHERE Id = 1""").SingleAsync());
        await transaction.RollbackAsync();

        Assert.Equal(baseline, await store.ReadSavedRevisionAsync());
        await using var observer = new GatewayDbContext(options);
        Assert.False(await observer.AppSettings.AnyAsync(row => row.Key == "Mcp.Enabled"));
    }

    [Fact]
    public async Task OperationalWritesAndNoOpSettingsDoNotCreatePendingConfiguration()
    {
        var (_, store, options) = await OpenAsync();
        var now = DateTime.UtcNow;
        await using var db = new GatewayDbContext(options);
        var provider = new ProviderRow { Id = "test-provider", BaseUrl = "https://example.invalid" };
        var key = new LocalApiKeyRow { Id = "test-key", KeyHash = "test-hash" };
        db.AddRange(provider, key);
        await db.SaveChangesAsync();
        var baseline = await store.ReadSavedRevisionAsync();

        key.LastUsedAtUtc = now;
        provider.QuotaReferenceJson = JsonSerializer.Serialize(new { plan = "display only" });
        provider.UpdatedAtUtc = now;
        db.AppSettings.Add(new AppSettingRow { Key = "Window.LastPosition", Value = "0,0", UpdatedAtUtc = now });
        db.LogicalRequests.Add(new LogicalRequestRow { Id = "usage-request", CreatedAtUtc = now });
        db.UpstreamAttempts.Add(new UpstreamAttemptRow
        {
            Id = "usage-attempt",
            LogicalRequestId = "usage-request",
            ProviderId = provider.Id,
            InputTokens = 20,
            OutputTokens = 5,
        });
        await db.SaveChangesAsync();
        Assert.Equal(baseline, await store.ReadSavedRevisionAsync());

        provider.Enabled = false;
        var setting = new AppSettingRow { Key = "Codex.AcceptClientToken", Value = "false", UpdatedAtUtc = now };
        db.Add(setting);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 2, await store.ReadSavedRevisionAsync());

        setting.UpdatedAtUtc = now.AddMinutes(1);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 2, await store.ReadSavedRevisionAsync());

        await db.Database.ExecuteSqlRawAsync(
            """UPDATE app_settings SET "Value" = "Value" WHERE "Key" = 'Codex.AcceptClientToken'""");
        Assert.Equal(baseline + 2, await store.ReadSavedRevisionAsync());

        db.AppSettings.Remove(setting);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 3, await store.ReadSavedRevisionAsync());
    }

    [Fact]
    public async Task Codex_connection_mode_updates_revision_only_for_real_changes()
    {
        var (_, store, options) = await OpenAsync();
        await using var db = new GatewayDbContext(options);
        var baseline = await store.ReadSavedRevisionAsync();
        var row = new AppSettingRow { Key = Core.CodexConnectionModeSettings.SettingKey, Value = "statistics", UpdatedAtUtc = DateTime.UtcNow };
        db.Add(row);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 1, await store.ReadSavedRevisionAsync());
        row.UpdatedAtUtc = row.UpdatedAtUtc.AddSeconds(1);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 1, await store.ReadSavedRevisionAsync());
        row.Value = "external";
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 2, await store.ReadSavedRevisionAsync());
        db.Remove(row);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 3, await store.ReadSavedRevisionAsync());
    }

    [Fact]
    public async Task SidebarQuotaToggle_PersistsBothDirectionsAndPreservesThresholds()
    {
        var (directories, revisions, _) = await OpenAsync();
        var repository = new SqliteGatewayConfigurationRepository(directories);
        var coordinator = new CodexQuotaProtectionCoordinator(repository.GetAppSettingAsync, repository.SetAppSettingsAsync);
        var fiveHour = GatewayRuntimeConfiguration.QuotaProtectionFiveHourThresholdSettingKey;
        var weekly = GatewayRuntimeConfiguration.QuotaProtectionWeeklyThresholdSettingKey;
        await repository.SetAppSettingsAsync(new Dictionary<string, string> { [fiveHour] = "12.5", [weekly] = "37.5" });
        var baseline = await revisions.ReadSavedRevisionAsync();
        Assert.True(await coordinator.LoadEnabledAsync());

        await coordinator.SetEnabledAsync(false);
        var reopened = new SqliteGatewayConfigurationRepository(directories);
        var reopenedCoordinator = new CodexQuotaProtectionCoordinator(reopened.GetAppSettingAsync, reopened.SetAppSettingsAsync);
        Assert.False(await reopenedCoordinator.LoadEnabledAsync());
        Assert.Equal(baseline + 1, await revisions.ReadSavedRevisionAsync());

        await reopenedCoordinator.SetEnabledAsync(false);
        Assert.Equal(baseline + 1, await revisions.ReadSavedRevisionAsync());
        await reopenedCoordinator.SetEnabledAsync(true);
        Assert.True(await coordinator.LoadEnabledAsync());
        Assert.Equal(baseline + 2, await revisions.ReadSavedRevisionAsync());
        Assert.Equal("12.5", await repository.GetAppSettingAsync(fiveHour));
        Assert.Equal("37.5", await repository.GetAppSettingAsync(weekly));
    }

    [Fact]
    public async Task SmartQuotaProtectionSetting_UpdatesRevisionOnlyForRealChanges()
    {
        var (_, store, options) = await OpenAsync();
        await using var db = new GatewayDbContext(options);
        var baseline = await store.ReadSavedRevisionAsync();
        var row = new AppSettingRow
        {
            Key = GatewayRuntimeConfiguration.QuotaProtectionSmartEnabledSettingKey,
            Value = "false",
            UpdatedAtUtc = DateTime.UtcNow
        };
        db.Add(row);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 1, await store.ReadSavedRevisionAsync());

        row.UpdatedAtUtc = row.UpdatedAtUtc.AddSeconds(1);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 1, await store.ReadSavedRevisionAsync());

        row.Value = "true";
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 2, await store.ReadSavedRevisionAsync());

        db.Remove(row);
        await db.SaveChangesAsync();
        Assert.Equal(baseline + 3, await store.ReadSavedRevisionAsync());
    }

    private async Task<(IDataDirectoryProvider Directories, GatewayConfigurationRevisionStore Store,
        DbContextOptions<GatewayDbContext> Options)> OpenAsync()
    {
        var directories = new LocalAppDataDirectoryProvider(dataDirectory: _root);
        await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = directories.GetFilePath("gateway.db") }.ToString())
            .Options;
        return (directories, new GatewayConfigurationRevisionStore(directories), options);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        var path = Path.Combine(_root, "gateway.db");
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 2 }.ToString());
        SqliteConnection.ClearPool(writer);
        SqliteConnection.ClearPool(reader);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } // A pooled SQLite connection can hold an isolated file on Windows.
    }
}
