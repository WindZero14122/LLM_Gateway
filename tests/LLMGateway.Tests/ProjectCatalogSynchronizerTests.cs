using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class ProjectCatalogSynchronizerTests
{
    private const string MachineId = "catalog-test-machine";

    [Fact]
    public async Task Existing_sidebar_projects_are_imported_with_workspace_and_default_focus()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.CreateSidebarProjectAsync("Alpha");
        var second = await fixture.CreateSidebarProjectAsync("Beta");

        var result = await fixture.Synchronizer.SynchronizeAllAsync(MachineId);

        Assert.Contains(ProjectCatalogSyncChange.Imported, result.Changes);
        Assert.Null(result.Warnings);
        var projects = await fixture.ContextRepository.ListProjectsAsync();
        Assert.Equal(2, projects.Count);
        Assert.Equal(
            new[] { first.Id, second.Id }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            projects.Select(project => project.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        foreach (var source in new[] { first, second })
        {
            var project = Assert.Single(projects, item => item.Id == source.Id);
            Assert.Equal(source.Name, project.Name);
            var workspace = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(project.Id));
            Assert.Equal(Path.GetFullPath(source.FolderPath), workspace.RootPath);
            Assert.True(workspace.IsActive);
            var workstream = Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(project.Id));
            Assert.Equal(project.DefaultWorkstreamId, workstream.Id);
            Assert.Equal(ProjectContextWorkstreamStatus.Active, workstream.Status);
            Assert.Equal(workspace.Id, workstream.WorkspaceId);
        }
    }

    [Fact]
    public async Task Create_project_persists_sidebar_context_workspace_focus_and_link_together()
    {
        await using var fixture = await Fixture.CreateAsync();
        var root = fixture.CreateDirectory("created");

        var result = await fixture.Synchronizer.CreateProjectAsync("Created together", root, MachineId);

        var sidebar = Assert.Single(await fixture.SidebarRepository.ListAsync());
        Assert.Equal(result.InspirationProjectId, sidebar.Id);
        Assert.Equal(Path.GetFullPath(root), sidebar.FolderPath);
        var project = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        Assert.Equal(result.ContextProjectId, project.Id);
        Assert.Equal(sidebar.Name, project.Name);
        var workspace = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(project.Id));
        Assert.Equal(result.WorkspaceId, workspace.Id);
        Assert.Equal(MachineId, workspace.MachineId);
        Assert.True(workspace.IsActive);
        var workstream = Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(project.Id));
        Assert.Equal(result.WorkstreamId, workstream.Id);
        Assert.Equal(project.DefaultWorkstreamId, workstream.Id);
        Assert.Equal(workspace.Id, workstream.WorkspaceId);
        await using var db = fixture.CreateDbContext();
        var link = Assert.Single(await db.InspirationProjectContextLinks.AsNoTracking().ToListAsync());
        Assert.Equal(project.Id, link.ContextProjectId);
        Assert.Equal(workspace.Id, link.ContextWorkspaceId);
        Assert.False(link.IsSourceDeleted);
    }

    [Fact]
    public async Task Repeated_synchronization_is_idempotent()
    {
        await using var fixture = await Fixture.CreateAsync();
        var source = await fixture.CreateSidebarProjectAsync("Stable");
        await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        var before = await fixture.ReadCountsAsync();

        var result = await fixture.Synchronizer.SynchronizeAllAsync(MachineId);

        Assert.DoesNotContain(ProjectCatalogSyncChange.Imported, result.Changes);
        Assert.Equal(before, await fixture.ReadCountsAsync());
        var project = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        Assert.Equal(source.Id, project.Id);
    }

    [Fact]
    public async Task Folder_rebinding_preserves_identity_and_moves_the_active_workspace()
    {
        await using var fixture = await Fixture.CreateAsync();
        var source = await fixture.CreateSidebarProjectAsync("Original");
        await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        var originalProject = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        var originalWorkspace = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(originalProject.Id));
        var newRoot = fixture.CreateDirectory("rebound");

        await fixture.SidebarRepository.BindFolderAsync(source.Id, newRoot);
        await fixture.Synchronizer.SynchronizeWorkspaceAsync(source.Id, MachineId, newRoot);

        var reboundProject = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        Assert.Equal(originalProject.Id, reboundProject.Id);
        var workspaces = await fixture.ContextRepository.ListWorkspacesAsync(reboundProject.Id);
        Assert.Equal(2, workspaces.Count);
        Assert.False(Assert.Single(workspaces, item => item.Id == originalWorkspace.Id).IsActive);
        var reboundWorkspace = Assert.Single(workspaces, item => item.Id != originalWorkspace.Id);
        Assert.True(reboundWorkspace.IsActive);
        Assert.Equal(Path.GetFullPath(newRoot), reboundWorkspace.RootPath);
        var workstream = Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(reboundProject.Id));
        Assert.Equal(reboundWorkspace.Id, workstream.WorkspaceId);
        var sidebar = Assert.Single(await fixture.SidebarRepository.ListAsync());
        Assert.Equal(Path.GetFullPath(newRoot), sidebar.FolderPath);
    }

    [Fact]
    public async Task First_rebinding_without_link_uses_the_new_folder_not_the_stale_source_path()
    {
        await using var fixture = await Fixture.CreateAsync();
        var source = await fixture.CreateSidebarProjectAsync("Unmapped");
        var newRoot = fixture.CreateDirectory("first-rebound");

        await fixture.SidebarRepository.BindFolderAsync(source.Id, newRoot);
        await fixture.Synchronizer.SynchronizeWorkspaceAsync(source.Id, MachineId, newRoot);

        var project = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        Assert.Equal(source.Id, project.Id);
        var workspace = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(project.Id));
        Assert.Equal(Path.GetFullPath(newRoot), workspace.RootPath);
        Assert.True(workspace.IsActive);
        await using var db = fixture.CreateDbContext();
        var link = Assert.Single(await db.InspirationProjectContextLinks.AsNoTracking().ToListAsync());
        Assert.Equal(workspace.Id, link.ContextWorkspaceId);
    }

    [Fact]
    public async Task Workspace_path_sync_imports_only_the_matching_sidebar_project()
    {
        await using var fixture = await Fixture.CreateAsync();
        var target = await fixture.CreateSidebarProjectAsync("Target");
        _ = await fixture.CreateSidebarProjectAsync("Other");

        var result = await fixture.Synchronizer.SynchronizeWorkspacePathAsync(MachineId, target.FolderPath);

        Assert.Contains(ProjectCatalogSyncChange.Imported, result.Changes);
        Assert.Contains(target.Id, result.SyncedProjectIds ?? Array.Empty<string>());
        var project = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        Assert.Equal(target.Id, project.Id);
        var workspace = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(project.Id));
        Assert.Equal(Path.GetFullPath(target.FolderPath), workspace.RootPath);
    }

    [Fact]
    public async Task Workspace_path_sync_does_not_cross_the_authorized_project_boundary()
    {
        await using var fixture = await Fixture.CreateAsync();
        var authorized = await fixture.CreateSidebarProjectAsync("Authorized");
        var other = await fixture.CreateSidebarProjectAsync("Other");

        var result = await fixture.Synchronizer.SynchronizeWorkspacePathAsync(
            MachineId,
            other.FolderPath,
            authorized.Id);

        Assert.Empty(result.SyncedProjectIds ?? Array.Empty<string>());
        Assert.Empty(await fixture.ContextRepository.ListProjectsAsync());
    }

    [Fact]
    public async Task Syncing_one_workspace_does_not_deactivate_another_local_worktree()
    {
        await using var fixture = await Fixture.CreateAsync();
        var source = await fixture.CreateSidebarProjectAsync("Parallel worktrees");
        await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        var project = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        var firstWorkspace = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(project.Id));
        var secondRoot = fixture.CreateDirectory("parallel-worktree");
        var secondWorkspace = await fixture.ContextRepository.RegisterWorkspaceAsync(
            project.Id,
            MachineId,
            secondRoot);

        await fixture.Synchronizer.SynchronizeWorkspaceAsync(
            source.Id,
            MachineId,
            firstWorkspace.RootPath);

        var workspaces = await fixture.ContextRepository.ListWorkspacesAsync(project.Id);
        Assert.True(Assert.Single(workspaces, item => item.Id == firstWorkspace.Id).IsActive);
        Assert.True(Assert.Single(workspaces, item => item.Id == secondWorkspace.Id).IsActive);
    }

    [Fact]
    public async Task Missing_workspace_folder_deactivates_workspace_and_reports_warning()
    {
        await using var fixture = await Fixture.CreateAsync();
        var source = await fixture.CreateSidebarProjectAsync("Missing");
        await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        var project = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        Directory.Delete(source.FolderPath, recursive: true);

        var result = await fixture.Synchronizer.SynchronizeAllAsync(MachineId);

        Assert.Contains(result.Warnings ?? Array.Empty<string>(), warning => warning.Contains("不存在", StringComparison.Ordinal));
        Assert.DoesNotContain(project.Id, result.ActiveWorkspaceIds ?? Array.Empty<string>());
        Assert.All(await fixture.ContextRepository.ListWorkspacesAsync(project.Id), workspace => Assert.False(workspace.IsActive));
    }

    [Fact]
    public async Task Deleting_sidebar_project_archives_context_and_keeps_a_tombstone()
    {
        await using var fixture = await Fixture.CreateAsync();
        var source = await fixture.CreateSidebarProjectAsync("Delete me");
        await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        var project = Assert.Single(await fixture.ContextRepository.ListProjectsAsync());
        var memory = await fixture.ContextRepository.StoreMemoryAsync(
            project.Id, null, null, "Keep this history", null, null, ["history"]);

        await fixture.Synchronizer.DeleteSidebarProjectAsync(source.Id);
        var second = await fixture.Synchronizer.SynchronizeAllAsync(MachineId);

        Assert.Empty(await fixture.ContextRepository.ListProjectsAsync());
        var archived = Assert.Single(await fixture.ContextRepository.ListProjectsAsync(includeArchived: true));
        Assert.True(archived.IsArchived);
        Assert.All(await fixture.ContextRepository.ListWorkspacesAsync(project.Id), workspace => Assert.False(workspace.IsActive));
        Assert.DoesNotContain(ProjectCatalogSyncChange.Imported, second.Changes);
        Assert.Contains((await fixture.ContextRepository.ListMemoriesAsync(project.Id)).Select(item => item.Id), id => id == memory.Id);
        await using var db = fixture.CreateDbContext();
        var link = Assert.Single(await db.InspirationProjectContextLinks.AsNoTracking().ToListAsync());
        Assert.True(link.IsSourceDeleted);
        Assert.Equal(project.Id, link.ContextProjectId);
        Assert.Empty(await fixture.SidebarRepository.ListAsync());
    }

    [Fact]
    public async Task Same_source_id_reappearing_does_not_bypass_the_deletion_tombstone()
    {
        await using var fixture = await Fixture.CreateAsync();
        var source = await fixture.CreateSidebarProjectAsync("Deleted");
        await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        await fixture.SidebarRepository.DeleteAndArchiveAsync(source.Id);
        await fixture.Synchronizer.SynchronizeDeletedAsync(source.Id);

        await using (var db = fixture.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            db.InspirationProjects.Add(new InspirationProjectRow
            {
                Id = source.Id,
                Name = source.Name,
                FolderPath = source.FolderPath,
                NormalizedFolderPath = source.FolderPath.ToUpperInvariant(),
                CreatedAtUtc = now,
                SortOrder = 0
            });
            db.InspirationProjectBindings.Add(new InspirationProjectBindingRow
            {
                ProjectId = source.Id,
                FolderPath = source.FolderPath,
                NormalizedFolderPath = source.FolderPath.ToUpperInvariant(),
                BoundAtUtc = now
            });
            await db.SaveChangesAsync();
        }

        var result = await fixture.Synchronizer.SynchronizeAllAsync(MachineId);

        Assert.Contains(result.Warnings ?? Array.Empty<string>(), warning => warning.Contains("tombstone", StringComparison.Ordinal));
        Assert.Empty(await fixture.ContextRepository.ListProjectsAsync());
        await using var verify = fixture.CreateDbContext();
        var link = Assert.Single(await verify.InspirationProjectContextLinks.AsNoTracking().ToListAsync());
        Assert.True(link.IsSourceDeleted);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root;
        private readonly LocalAppDataDirectoryProvider _directories;
        private readonly SqliteGatewayConfigurationRepository _databaseInitializer;
        private readonly DbContextOptions<GatewayDbContext> _options;

        private Fixture(
            string root,
            LocalAppDataDirectoryProvider directories,
            SqliteGatewayConfigurationRepository databaseInitializer,
            SqliteInspirationProjectRepository sidebarRepository,
            SqliteProjectContextRepository contextRepository,
            ProjectCatalogSynchronizer synchronizer)
        {
            _root = root;
            _directories = directories;
            _databaseInitializer = databaseInitializer;
            _options = databaseInitializer.DatabaseOptions;
            SidebarRepository = sidebarRepository;
            ContextRepository = contextRepository;
            Synchronizer = synchronizer;
        }

        public SqliteInspirationProjectRepository SidebarRepository { get; }
        public SqliteProjectContextRepository ContextRepository { get; }
        public ProjectCatalogSynchronizer Synchronizer { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "LLMGateway.CatalogSynchronizer", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var databaseInitializer = new SqliteGatewayConfigurationRepository(directories);
            await databaseInitializer.InitializeAsync();
            var sidebarRepository = new SqliteInspirationProjectRepository(directories);
            var contextRepository = new SqliteProjectContextRepository(databaseInitializer.DatabaseOptions);
            var synchronizer = new ProjectCatalogSynchronizer(databaseInitializer.DatabaseOptions, databaseInitializer);
            return new Fixture(root, directories, databaseInitializer, sidebarRepository, contextRepository, synchronizer);
        }

        public string CreateDirectory(string name)
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public Task<LLMGateway.Core.Inspirations.InspirationProject> CreateSidebarProjectAsync(string name)
            => SidebarRepository.CreateAsync(name, CreateDirectory(name));

        public async Task<(int Projects, int Workspaces, int Workstreams, int Links)> ReadCountsAsync()
        {
            await using var db = new GatewayDbContext(_options);
            return (
                await db.ProjectContextProjects.CountAsync(),
                await db.ProjectContextWorkspaces.CountAsync(),
                await db.ProjectContextWorkstreams.CountAsync(),
                await db.InspirationProjectContextLinks.CountAsync());
        }

        public GatewayDbContext CreateDbContext() => new(_options);

        public ValueTask DisposeAsync()
        {
            _ = _directories;
            _ = _databaseInitializer;
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
