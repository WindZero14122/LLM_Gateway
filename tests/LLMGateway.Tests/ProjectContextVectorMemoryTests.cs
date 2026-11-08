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

        // Store three memories with different embedding vectors
        var m1 = await repo.StoreMemoryAsync(
            projectId,
            workspaceId: "space-1",
            workstreamId: null,
            content: "First memory about authentication",
            embedding: new float[] { 1.0f, 0.0f, 0.0f },
            tags: new[] { "auth", "v1" });

        var m2 = await repo.StoreMemoryAsync(
            projectId,
            workspaceId: "space-1",
            workstreamId: null,
            content: "Second memory about database schema",
            embedding: new float[] { 0.70f, 0.70f, 0.0f },
            tags: new[] { "db" });

        var m3 = await repo.StoreMemoryAsync(
            projectId,
            workspaceId: "space-1",
            workstreamId: null,
            content: "Third memory about UI frontend",
            embedding: new float[] { 0.0f, 0.0f, 1.0f },
            tags: new[] { "ui" });

        // Query vector closest to m1 (1, 0, 0)
        var query = new float[] { 0.95f, 0.05f, 0.0f };
        var results = await repo.SearchMemoriesAsync(projectId, query, limit: 2);

        Assert.Equal(2, results.Count);
        Assert.Equal(m1.Id, results[0].MemoryId);
        Assert.Equal(m2.Id, results[1].MemoryId);
        Assert.True(results[0].Score > results[1].Score);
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

        await repo.StoreMemoryAsync("proj-A", "ws-1", null, "A-data", new float[] { 1,0,0 });
        await repo.StoreMemoryAsync("proj-B", "ws-2", null, "B-data", new float[] { 1,0,0 });

        var resA = await repo.SearchMemoriesAsync("proj-A", new float[] { 1,0,0 });
        Assert.Single(resA);
        Assert.Equal("A-data", resA[0].Content);

        var resWs = await repo.SearchMemoriesAsync("proj-A", new float[] { 1,0,0 }, workspaceId: "ws-other");
        Assert.Empty(resWs);
    }
}
