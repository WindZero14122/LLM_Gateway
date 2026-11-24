using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Tests;

public sealed class IntegratedUpgradeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_release_schemas_upgrade_without_losing_configuration(bool vectorRelease)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgw-upgrade-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}").Options;
        await using var db = new GatewayDbContext(options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var generator = db.GetService<IMigrationsSqlGenerator>();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE __EFMigrationsHistory (MigrationId TEXT NOT NULL PRIMARY KEY, ProductVersion TEXT NOT NULL)");
        foreach (var pair in assembly.Migrations)
        {
            var sync = pair.Key.Contains("WebDavSync") || pair.Key.Contains("SyncChangeTracking") || pair.Key.Contains("ConflictResolutionTracking");
            var vector = pair.Key.Contains("ProjectContext") || pair.Key.Contains("ModelTypeNormalization");
            if (vectorRelease ? sync : vector) continue;
            var migration = assembly.CreateMigration(pair.Value, db.Database.ProviderName!);
            foreach (var command in generator.Generate(migration.UpOperations, db.Model))
                await db.Database.ExecuteSqlRawAsync(command.CommandText);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO __EFMigrationsHistory VALUES ({pair.Key}, {"10.0.0"})");
        }
        await db.Database.ExecuteSqlRawAsync("INSERT INTO providers (Id, Name, BaseUrl, ProtectedApiKey, Kind, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc) VALUES ('upgrade-provider', 'Upgrade Provider', '', '', 'CodexOAuth', 1, 0, '2026-11-10T00:00:00Z', '2026-11-10T00:00:00Z')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO oauth_accounts (Id, ProviderId, Kind, DisplayName, SubjectId, Enabled, State, MetadataJson, CreatedAtUtc, UpdatedAtUtc) VALUES ('upgrade-account', 'upgrade-provider', 'Codex', 'Upgrade Account', 'upgrade-subject', 1, 'Ready', '', '2026-11-10T00:00:00Z', '2026-11-10T00:00:00Z')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO logical_requests (Id, StartedAtUtc, PublicModelId, IsStreaming, FinalStatus, FinalStatusCode, DurationMilliseconds, CreatedAtUtc) VALUES ('upgrade-request', '2026-11-10T00:00:00Z', 'upgrade-model', 0, 'Succeeded', 200, 100, '2026-11-10T00:00:00Z')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO codex_oauth_quota_snapshots (Id, ProviderId, AccountId, FetchedAtUtc, PrimaryUsedPercent, PrimaryWindowMinutes) VALUES ('upgrade-snapshot', 'upgrade-provider', 'upgrade-account', '2026-11-10T00:00:00Z', '12.5', 300)");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO app_settings (Key, Value, UpdatedAtUtc) VALUES ('UpgradeSentinel', 'preserve-me', '2026-11-10T00:00:00Z')");
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        Assert.Equal("preserve-me", await repository.GetAppSettingAsync("UpgradeSentinel"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await db.SyncConflicts.CountAsync());
        Assert.Equal(0, await db.ProjectContextMemories.CountAsync());
        var upgradedRequest = await db.LogicalRequests.AsNoTracking().SingleAsync(row => row.Id == "upgrade-request");
        Assert.Equal("upgrade-model", upgradedRequest.PublicModelId);
        Assert.Null(upgradedRequest.FinishedAtUtc);
        var upgradedSnapshot = await db.CodexOAuthQuotaSnapshots.AsNoTracking().SingleAsync(row => row.Id == "upgrade-snapshot");
        Assert.Equal("upgrade-account", upgradedSnapshot.AccountId);
        Assert.Equal(12.5m, upgradedSnapshot.PrimaryUsedPercent);
        Assert.Null(upgradedSnapshot.AccountScopeKey);
    }
}
