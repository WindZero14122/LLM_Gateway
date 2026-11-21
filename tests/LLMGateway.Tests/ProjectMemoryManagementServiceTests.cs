using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.ProjectContext;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class ProjectMemoryManagementServiceTests
{
    [Fact]
    public async Task Workspace_list_includes_project_shared_memories()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Project architecture standard", null, null, ["development-standard"]);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceA, null, "Workspace A note", null, null, ["temporary"]);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);

        Assert.Null(error);
        Assert.NotNull(response);
        Assert.Contains(response.Memories, item => item.WorkspaceId is null && item.Content == "Project architecture standard");
        Assert.Contains(response.Memories, item => item.WorkspaceId == fixture.WorkspaceA && item.Content == "Workspace A note");
        Assert.DoesNotContain(response.Memories, item => item.WorkspaceId == fixture.WorkspaceB);
    }

    [Fact]
    public async Task Workspace_list_excludes_other_workspace_memories()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceA, null, "Private A", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceB, null, "Private B", null, null, []);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);

        Assert.Null(error);
        Assert.NotNull(response);
        var item = Assert.Single(response.Memories);
        Assert.Equal("Private A", item.Content);
    }

    [Fact]
    public async Task Shared_list_excludes_workspace_private_memories()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Shared standard", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, fixture.WorkspaceA, null, "Private A", null, null, []);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(
            fixture.ProjectId,
            workspaceId: null,
            query: null,
            includeWorkspaceMemories: false);

        Assert.Null(error);
        Assert.NotNull(response);
        var item = Assert.Single(response.Memories);
        Assert.Equal("Shared standard", item.Content);
        Assert.Null(item.WorkspaceId);
    }

    [Fact]
    public async Task Host_management_search_filters_content_and_tags_before_limit()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Newer unrelated", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Older matching content", null, null, []);
        await fixture.Repository.StoreMemoryAsync(fixture.ProjectId, null, null, "Tagged fact", null, null, ["architecture-rule"]);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (contentResponse, contentError) = await service.ListMemoriesAsync(
            fixture.ProjectId,
            query: "matching",
            limit: 1);
        var (tagResponse, tagError) = await service.ListMemoriesAsync(
            fixture.ProjectId,
            query: "architecture-rule",
            limit: 1);

        Assert.Null(contentError);
        Assert.Equal("Older matching content", Assert.Single(contentResponse!.Memories).Content);
        Assert.Null(tagError);
        Assert.Equal("Tagged fact", Assert.Single(tagResponse!.Memories).Content);
    }

    [Fact]
    public async Task Workspace_id_must_belong_to_selected_project()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (response, error) = await service.ListMemoriesAsync(fixture.ProjectId, "other-workspace");

        Assert.Null(response);
        Assert.Equal(ProjectContextErrorCodes.ScopeMismatch, error?.Code);
    }

    [Fact]
    public async Task Store_and_forget_are_available_to_host_management_service()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (stored, storeError) = await service.StoreMemoryAsync(
            fixture.ProjectId, "Current focus is GUI memory management", "project", null, ["focus"]);
        Assert.Null(storeError);
        Assert.NotNull(stored);

        var (listed, listError) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);
        Assert.Null(listError);
        Assert.Contains(listed!.Memories, item => item.Id == stored.MemoryId);

        var (forgotten, forgetError) = await service.ForgetMemoryAsync(fixture.ProjectId, stored.MemoryId);
        Assert.Null(forgetError);
        Assert.True(forgotten);

        var (after, afterError) = await service.ListMemoriesAsync(fixture.ProjectId, fixture.WorkspaceA);
        Assert.Null(afterError);
        Assert.DoesNotContain(after!.Memories, item => item.Id == stored.MemoryId);
    }

    [Fact]
    public async Task Development_standard_tag_is_returned_by_project_memory_list_for_gui()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());

        var (stored, error) = await service.StoreMemoryAsync(
            fixture.ProjectId,
            "Every Harness must read AGENTS.md before editing.",
            "project",
            null,
            [ProjectContextConstants.CoreStandardTag]);
        Assert.Null(error);
        Assert.NotNull(stored);

        var (listed, listError) = await service.ListMemoriesAsync(fixture.ProjectId);
        Assert.Null(listError);
        var item = Assert.Single(listed!.Memories);
        Assert.Contains(ProjectContextConstants.CoreStandardTag, item.Tags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Create_project_normalizes_valid_workspace_root_before_persisting()
    {
        await using var fixture = await Fixture.CreateAsync(createWorkspaces: false);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var baseRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(baseRoot, "workspace");
        Directory.CreateDirectory(root);
        try
        {
            var (project, workstream, error) = await service.CreateProjectAsync(
                "Normalized GUI root", root + Path.DirectorySeparatorChar + "..", "memory-management-machine");

            Assert.NotNull(project);
            Assert.NotNull(workstream);
            Assert.Null(error);
            Assert.Equal(Path.GetFullPath(baseRoot), Assert.Single(await fixture.Repository.ListWorkspacesAsync(project.Id)).RootPath);
        }
        finally
        {
            if (Directory.Exists(baseRoot)) Directory.Delete(baseRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Create_project_initializes_workspace_and_default_active_workstream()
    {
        await using var fixture = await Fixture.CreateAsync(createWorkspaces: false);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (project, workstream, error) = await service.CreateProjectAsync(
                "GUI bootstrap project", root, "memory-management-machine");

            Assert.Null(error);
            Assert.NotNull(project);
            Assert.NotNull(workstream);
            Assert.Equal(workstream.Id, project.DefaultWorkstreamId);
            Assert.Equal("Main Development", workstream.Title);
            Assert.Equal(ProjectContextWorkstreamStatus.Active, workstream.Status);
            var workspaces = await fixture.Repository.ListWorkspacesAsync(project.Id);
            var workspace = Assert.Single(workspaces);
            Assert.Equal(Path.GetFullPath(root), workspace.RootPath);
            Assert.Equal(workstream.Id, Assert.Single(await fixture.Repository.ListWorkstreamsAsync(project.Id)).Id);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Legacy_create_project_overload_still_resolves_with_default_token()
    {
        await using var fixture = await Fixture.CreateAsync(createWorkspaces: false);
        var service = new ProjectMemoryManagementService(fixture.Repository, new FakeEmbedder());
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (project, workstream, error) = await service.CreateProjectAsync(
                "Legacy overload",
                root,
                "memory-management-machine",
                default);

            Assert.Null(error);
            Assert.NotNull(project);
            Assert.NotNull(workstream);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeEmbedder : IProjectContextEmbedder
    {
        public Task<(float[]? Embedding, string? ModelKey, string? Warning)> GenerateAsync(
            string text,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<(float[]?, string?, string?)>(([1f, 0f, 0f], "provider/model", null));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly string _rootA;
        private readonly string _rootB;

        private Fixture(
            SqliteConnection connection,
            SqliteProjectContextRepository repository,
            string projectId,
            string workspaceA,
            string workspaceB,
            string rootA,
            string rootB)
        {
            _connection = connection;
            Repository = repository;
            ProjectId = projectId;
            WorkspaceA = workspaceA;
            WorkspaceB = workspaceB;
            _rootA = rootA;
            _rootB = rootB;
        }

        public SqliteProjectContextRepository Repository { get; }
        public string ProjectId { get; }
        public string WorkspaceA { get; }
        public string WorkspaceB { get; }

        public static async Task<Fixture> CreateAsync(bool createWorkspaces = true)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(connection).Options;
            await using (var db = new GatewayDbContext(options))
                await db.Database.EnsureCreatedAsync();

            var repository = new SqliteProjectContextRepository(options);
            var project = await repository.CreateProjectAsync("Memory management project");
            var rootA = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"), "a");
            var rootB = Path.Combine(Path.GetTempPath(), "LLMGateway.MemoryManagement", Guid.NewGuid().ToString("N"), "b");
            if (!createWorkspaces)
                return new Fixture(connection, repository, project.Id, string.Empty, string.Empty, rootA, rootB);
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            var workspaceA = await repository.RegisterWorkspaceAsync(project.Id, "memory-management-machine", rootA);
            var workspaceB = await repository.RegisterWorkspaceAsync(project.Id, "memory-management-machine", rootB);
            return new Fixture(connection, repository, project.Id, workspaceA.Id, workspaceB.Id, rootA, rootB);
        }

        public ValueTask DisposeAsync()
        {
            _connection.Dispose();
            var root = Path.GetDirectoryName(_rootA);
            if (root is not null && Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
