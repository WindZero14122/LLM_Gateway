using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ProjectContextVectorMemoryTests
{
    [Fact]
    public async Task Store_and_search_memories_cosine_similarity_ranks_correctly()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
        }

        var repo = new SqliteProjectContextRepository(options);
        var projectId = "test-proj-1";
        const string modelKey = "provider/model-a";

        // Store three memories with different embedding vectors
        var m1 = await repo.StoreMemoryAsync(
            projectId,
            workspaceId: "space-1",
            workstreamId: null,
            content: "First memory about authentication",
            embeddingModelKey: modelKey,
            embedding: new float[] { 1.0f, 0.0f, 0.0f },
            tags: new[] { "auth", "v1" });

        var m2 = await repo.StoreMemoryAsync(
            projectId,
            workspaceId: "space-1",
            workstreamId: null,
            content: "Second memory about database schema",
            embeddingModelKey: modelKey,
            embedding: new float[] { 0.70f, 0.70f, 0.0f },
            tags: new[] { "db" });

        var m3 = await repo.StoreMemoryAsync(
            projectId,
            workspaceId: "space-1",
            workstreamId: null,
            content: "Third memory about UI frontend",
            embeddingModelKey: modelKey,
            embedding: new float[] { 0.0f, 0.0f, 1.0f },
            tags: new[] { "ui" });

        // Query vector closest to m1 (1, 0, 0)
        var query = new float[] { 0.95f, 0.05f, 0.0f };
        var results = await repo.SearchMemoriesAsync(projectId, modelKey, query, limit: 2);

        Assert.Equal(2, results.Count);
        Assert.Equal(m1.Id, results[0].MemoryId);
        Assert.Equal(m2.Id, results[1].MemoryId);
        Assert.True(results[0].Score > results[1].Score);
        Assert.All(results, result => Assert.Equal("vector", result.MatchType));
        Assert.Empty(await repo.SearchMemoriesAsync(projectId, "provider/model-b", query));
    }

    [Fact]
    public async Task Memory_search_isolates_across_projects_and_workspaces()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
        }

        var repo = new SqliteProjectContextRepository(options);

        await repo.StoreMemoryAsync("proj-A", "ws-1", null, "A-data", "model", new float[] { 1,0,0 });
        await repo.StoreMemoryAsync("proj-B", "ws-2", null, "B-data", "model", new float[] { 1,0,0 });

        var resA = await repo.SearchMemoriesAsync("proj-A", "model", new float[] { 1,0,0 });
        Assert.Single(resA);
        Assert.Equal("A-data", resA[0].Content);

        var resWs = await repo.SearchMemoriesAsync("proj-A", "model", new float[] { 1,0,0 }, workspaceId: "ws-other");
        Assert.Empty(resWs);
    }

    [Fact]
    public async Task Keyword_search_finds_memories_without_vectors_and_forget_hides_them()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(connection).Options;
        await using (var db = new GatewayDbContext(options))
            await db.Database.EnsureCreatedAsync();

        var repo = new SqliteProjectContextRepository(options);
        var item = await repo.StoreMemoryAsync(
            "project", "workspace", null, "Use SQLite WAL for project memory", null, null, new[] { "storage", "sqlite" });
        var chineseItem = await repo.StoreMemoryAsync(
            "project", "workspace", null, "Agent 跨会话记忆按项目共享", null, null, new[] { "项目" });

        var results = await repo.SearchMemoriesByTextAsync("project", "SQLite project memory");
        Assert.Single(results);
        Assert.Equal(item.Id, results[0].MemoryId);
        Assert.Equal("keyword", results[0].MatchType);

        var chineseResults = await repo.SearchMemoriesByTextAsync("project", "项目记忆怎么共享");
        Assert.Contains(chineseResults, result => result.MemoryId == chineseItem.Id);

        Assert.True(await repo.ForgetMemoryAsync("project", item.Id));
        Assert.False(await repo.ForgetMemoryAsync("project", item.Id));
        Assert.Empty(await repo.SearchMemoriesByTextAsync("project", "SQLite project memory"));
        Assert.Single(await repo.SearchMemoriesByTextAsync("project", "项目记忆怎么共享"));
        Assert.Empty(await repo.SearchMemoriesAsync("project", "model", new float[] { 1, 0, 0 }));
    }

    [Fact]
    public async Task Upgrade_preserves_legacy_memories_for_keyword_fallback()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(connection).Options;
        await using var db = new GatewayDbContext(options);
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO project_context_memories
                (Id, ProjectId, WorkspaceId, WorkstreamId, Content, EmbeddingJson, EmbeddingModelKey, EmbeddingDimensions, TagsJson, IsArchived, CreatedAtUtc, UpdatedAtUtc)
            VALUES
                ('legacy-1', 'legacy-project', NULL, NULL, 'Legacy vector memory about routing', '[0.25,0.75]', NULL, 0, '["legacy"]', 0, '2026-11-08T00:00:00.0000000Z', '2026-11-08T00:00:00.0000000Z')
            """);

        var repo = new SqliteProjectContextRepository(options);
        var keywordResults = await repo.SearchMemoriesByTextAsync("legacy-project", "routing memory");
        Assert.Single(keywordResults);
        Assert.Equal("legacy-1", keywordResults[0].MemoryId);
        Assert.Empty(await repo.SearchMemoriesAsync("legacy-project", "provider/new-model", new float[] { 0.25f, 0.75f }));
    }
}
