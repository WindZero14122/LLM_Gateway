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
        await db.Database.ExecuteSqlRawAsync("INSERT INTO app_settings (Key, Value, UpdatedAtUtc) VALUES ('UpgradeSentinel', 'preserve-me', '2026-11-10T00:00:00Z')");
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        Assert.Equal("preserve-me", await repository.GetAppSettingAsync("UpgradeSentinel"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await db.SyncConflicts.CountAsync());
        Assert.Equal(0, await db.ProjectContextMemories.CountAsync());
    }
}
