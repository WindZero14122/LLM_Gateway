using System.Text.Json;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed class WebDavSyncTests
{
    private sealed class FakeSecretProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "ENC:" + plaintext;
        public string Unprotect(string protectedValue) => protectedValue.StartsWith("ENC:") ? protectedValue[4..] : protectedValue;
    }

    private static DbContextOptions<GatewayDbContext> CreateInMemoryOptions(SqliteConnection connection)
    {
        return new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(connection)
            .Options;
    }

    [Fact]
    public async Task SyncSnapshotReader_FiltersScope_And_ProtectsSecrets()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 42 });
            db.InspirationProjects.Add(new InspirationProjectRow
            {
                Id = "p1",
                Name = "Project Alpha",
                FolderPath = "D:\\Code\\Alpha",
                NormalizedFolderPath = "d:/code/alpha",
                CreatedAtUtc = DateTime.UtcNow,
                SortOrder = 0
            });
            db.InspirationItems.Add(new InspirationItemRow
            {
                Id = "item1",
                WorkspaceId = "ws1",
                Title = "Idea 1",
                Body = "Body 1",
                Priority = InspirationPriority.P1,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            db.AppSettings.Add(new AppSettingRow
            {
                Key = "Search.Strategy",
                Value = "Aggressive",
                UpdatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var protector = new FakeSecretProtector();
        await using (var db = new GatewayDbContext(options))
        {
            // SyncApiKeys = false by default
            var scope = new SyncScopeOptions(
                SyncConfiguration: false,
                SyncSettings: true,
                SyncProjects: true,
                SyncInspirations: true,
                SyncApiKeys: false);

            var snapshot = await SyncSnapshotReader.ReadSnapshotAsync(db, scope, protector);

            Assert.Equal(42L, snapshot.DataRevision);
            Assert.Null(snapshot.ConfigurationGraph);
            Assert.Single(snapshot.Projects);
            Assert.Equal("Project Alpha", snapshot.Projects[0].Name);
            Assert.Single(snapshot.Inspirations);
            Assert.Equal("Idea 1", snapshot.Inspirations[0].Title);
            Assert.Single(snapshot.Settings);
            Assert.Equal("Aggressive", snapshot.Settings[0].Value);
            Assert.Empty(snapshot.Secrets);
        }
    }

    [Fact]
    public async Task SyncImportWriter_AppliesSnapshot_IncrementsRevision_And_HandlesUnboundProjects()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 10 });
            await db.SaveChangesAsync();
        }

        var protector = new FakeSecretProtector();
        var remoteProjects = new[]
        {
            new PortableProject("proj_remote_1", "Cloud Project 1", 0, DateTime.UtcNow, false),
            new PortableProject("proj_remote_2", "Cloud Project 2", 1, DateTime.UtcNow, false)
        };
        var remoteInspirations = new[]
        {
            new PortableInspiration("insp_1", null, "Synced Card", "Card Body", InspirationPriority.P0, false, "web", DateTime.UtcNow, DateTime.UtcNow, null, false, null, Array.Empty<PortableInspirationAttachment>())
        };

        var snapshot = new LocalSyncSnapshot(
            10,
            null,
            remoteProjects,
            remoteInspirations,
            Array.Empty<PortableSetting>(),
            Array.Empty<PortableSecret>());

        await using (var db = new GatewayDbContext(options))
        {
            var applied = await SyncImportWriter.TryApplySnapshotAsync(db, snapshot, protector, expectedDataRevision: 10);
            Assert.True(applied);

            var state = await db.SyncDatabaseStates.SingleAsync();
            Assert.Equal(11L, state.DataRevision);

            var projects = await db.InspirationProjects.OrderBy(p => p.SortOrder).ToListAsync();
            Assert.Equal(2, projects.Count);
            // Verify unbound normalized path uniqueness
            Assert.NotEqual(projects[0].NormalizedFolderPath, projects[1].NormalizedFolderPath);
            Assert.StartsWith("unbound://", projects[0].NormalizedFolderPath);
            Assert.StartsWith("unbound://", projects[1].NormalizedFolderPath);

            var items = await db.InspirationItems.ToListAsync();
            Assert.Single(items);
            Assert.Equal("Synced Card", items[0].Title);
        }
    }

    [Fact]
    public async Task SyncImportWriter_RejectsMismatchedRevision_WhenConcurrentEditOccurred()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = CreateInMemoryOptions(connection);
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.SyncDatabaseStates.Add(new SyncDatabaseStateRow { Id = 1, DataRevision = 15 });
            await db.SaveChangesAsync();
        }

        var protector = new FakeSecretProtector();
        var snapshot = new LocalSyncSnapshot(
            10,
            null,
            Array.Empty<PortableProject>(),
            Array.Empty<PortableInspiration>(),
            Array.Empty<PortableSetting>(),
            Array.Empty<PortableSecret>());

        await using (var db = new GatewayDbContext(options))
        {
            // Expected revision 10 but database is currently at 15
            var applied = await SyncImportWriter.TryApplySnapshotAsync(db, snapshot, protector, expectedDataRevision: 10);
            Assert.False(applied);

            var state = await db.SyncDatabaseStates.SingleAsync();
            Assert.Equal(15L, state.DataRevision);
        }
    }
}
