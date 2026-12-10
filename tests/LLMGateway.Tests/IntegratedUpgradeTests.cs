using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LLMGateway.Tests;

public sealed class IntegratedUpgradeTests
{
    // These are the two parent schemas of the 0.70.1 integration (53bd9e8).
    // Do not let later migrations silently become part of a historical fixture.
    private const string LastCommonMigration = "202610230024_InspirationPriorityDecision";
    private const string ProjectFolderMigration = "202612090056_ProjectFolderBindings";
    private static readonly string[] VectorMigrations =
    [
        "202611070025_ProjectContextSchema",
        "202611080026_ModelTypeNormalization",
        "202611080027_ProjectContextMemories",
        "202611090028_ProjectContextVectorMemoryIntegrity"
    ];
    private static readonly string[] WebDavMigrations =
    [
        "202611080025_WebDavSync",
        "202611090001_SyncChangeTracking",
        "202611090002_ConflictResolutionTracking"
    ];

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
        var common = assembly.Migrations.Keys
            .Where(id => string.CompareOrdinal(id, LastCommonMigration) <= 0)
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(24, common.Length);
        Assert.Equal(LastCommonMigration, common[^1]);
        var fixtureMigrations = common.Concat(vectorRelease ? VectorMigrations : WebDavMigrations).ToArray();
        foreach (var id in fixtureMigrations)
        {
            var migration = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!);
            foreach (var command in generator.Generate(migration.UpOperations, db.Model))
                await db.Database.ExecuteSqlRawAsync(command.CommandText);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO __EFMigrationsHistory VALUES ({id}, {"10.0.0"})");
        }
        Assert.Equal(fixtureMigrations, await db.Database.GetAppliedMigrationsAsync());
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
        var branchPrerequisite = vectorRelease ? WebDavMigrations[0] : VectorMigrations[0];
        Assert.Contains(branchPrerequisite, pending);
        Assert.Contains(ProjectFolderMigration, pending);
        Assert.True(pending.IndexOf(branchPrerequisite) < pending.IndexOf(ProjectFolderMigration));
        await db.Database.ExecuteSqlRawAsync("INSERT INTO providers (Id, Name, BaseUrl, ProtectedApiKey, Kind, Enabled, SortOrder, CreatedAtUtc, UpdatedAtUtc) VALUES ('upgrade-provider', 'Upgrade Provider', '', '', 'CodexOAuth', 1, 0, '2026-11-10T00:00:00Z', '2026-11-10T00:00:00Z')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO oauth_accounts (Id, ProviderId, Kind, DisplayName, SubjectId, Enabled, State, MetadataJson, CreatedAtUtc, UpdatedAtUtc) VALUES ('upgrade-account', 'upgrade-provider', 'Codex', 'Upgrade Account', 'upgrade-subject', 1, 'Ready', '', '2026-11-10T00:00:00Z', '2026-11-10T00:00:00Z')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO logical_requests (Id, StartedAtUtc, PublicModelId, IsStreaming, FinalStatus, FinalStatusCode, DurationMilliseconds, CreatedAtUtc) VALUES ('upgrade-request', '2026-11-10T00:00:00Z', 'upgrade-model', 0, 'Succeeded', 200, 100, '2026-11-10T00:00:00Z')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO codex_oauth_quota_snapshots (Id, ProviderId, AccountId, FetchedAtUtc, PrimaryUsedPercent, PrimaryWindowMinutes) VALUES ('upgrade-snapshot', 'upgrade-provider', 'upgrade-account', '2026-11-10T00:00:00Z', '12.5', 300)");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO app_settings (Key, Value, UpdatedAtUtc) VALUES ('UpgradeSentinel', 'preserve-me', '2026-11-10T00:00:00Z')");
        const string projectId = "upgrade-project";
        const string projectName = "Upgrade Project";
        var legacyPath = Path.Combine(root, "legacy-project-folder");
        var expectedPath = vectorRelease ? legacyPath : Path.Combine(root, "local-webdav-folder");
        var createdAt = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inspiration_projects (Id, Name, FolderPath, NormalizedFolderPath, CreatedAtUtc, SortOrder)
            VALUES ({projectId}, {projectName}, {legacyPath}, {legacyPath.ToUpperInvariant()}, {createdAt}, 0)
            """);
        if (!vectorRelease)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inspiration_project_bindings (ProjectId, FolderPath, NormalizedFolderPath, BoundAtUtc)
                VALUES ({projectId}, {expectedPath}, {expectedPath.ToUpperInvariant()}, {createdAt})
                """);
        }

        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        Assert.Equal("preserve-me", await repository.GetAppSettingAsync("UpgradeSentinel"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await db.SyncConflicts.CountAsync());
        Assert.Equal(0, await db.ProjectContextMemories.CountAsync());
        Assert.True(await db.Providers.AnyAsync(row => row.Id == "upgrade-provider"));
        Assert.True(await db.OAuthAccounts.AnyAsync(row => row.Id == "upgrade-account" && row.ProviderId == "upgrade-provider"));
        var project = Assert.Single(await new SqliteInspirationProjectRepository(directories).ListAsync());
        Assert.Equal(projectId, project.Id);
        Assert.Equal(projectName, project.Name);
        Assert.Equal(expectedPath, project.FolderPath);
        Assert.Equal(1L, project.CatalogRevision);
        var folder = Assert.Single(project.Folders);
        Assert.False(string.IsNullOrWhiteSpace(folder.Id));
        Assert.Equal(expectedPath, folder.FolderPath);
        var binding = await db.InspirationProjectBindings.AsNoTracking().SingleAsync();
        Assert.Equal(folder.Id, binding.Id);
        Assert.Equal(0, binding.SortOrder);
        var upgradedRequest = await db.LogicalRequests.AsNoTracking().SingleAsync(row => row.Id == "upgrade-request");
        Assert.Equal("upgrade-model", upgradedRequest.PublicModelId);
        Assert.Null(upgradedRequest.FinishedAtUtc);
        var upgradedSnapshot = await db.CodexOAuthQuotaSnapshots.AsNoTracking().SingleAsync(row => row.Id == "upgrade-snapshot");
        Assert.Equal("upgrade-account", upgradedSnapshot.AccountId);
        Assert.Equal(12.5m, upgradedSnapshot.PrimaryUsedPercent);
        Assert.Null(upgradedSnapshot.AccountScopeKey);
    }
}
