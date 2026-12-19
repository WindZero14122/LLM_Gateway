using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.ProjectContext;
using LLMGateway.Server.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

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

    [Fact]
    public async Task Changing_folder_order_and_removing_bindings_preserves_workspace_history_and_files()
    {
        await using var fixture = await Fixture.CreateAsync();
        var firstPath = fixture.CreateDirectory("primary-multi");
        var secondPath = fixture.CreateDirectory("secondary-multi");
        var manualPath = fixture.CreateDirectory("manual-worktree");
        var replacementPath = fixture.CreateDirectory("replacement-multi");
        var retainedFile = Path.Combine(firstPath, "keep.txt");
        await File.WriteAllTextAsync(retainedFile, "no filesystem deletion");

        var created = await fixture.Synchronizer.CreateProjectAsync("Multiple", [firstPath, secondPath], MachineId);
        var stored = Assert.Single(await fixture.SidebarRepository.ListAsync());
        Assert.Equal([firstPath, secondPath], stored.Folders.Select(folder => folder.FolderPath));
        Assert.Equal(firstPath, stored.FolderPath);
        var firstId = stored.Folders[0].Id;
        var secondId = stored.Folders[1].Id;
        var manual = await fixture.ContextRepository.RegisterWorkspaceAsync(stored.Id, MachineId, manualPath);
        var history = await fixture.ContextRepository.StoreMemoryAsync(
            stored.Id, created.WorkspaceId, null, "This workspace history survives unbind", null, null, ["history"]);
        var oldSecondary = Assert.Single(
            await fixture.ContextRepository.ListWorkspacesAsync(stored.Id), workspace => workspace.RootPath == secondPath);

        var edited = await fixture.Synchronizer.UpdateProjectAsync(stored.Id, stored.CatalogRevision, "Renamed",
            [new(secondId, secondPath), new(firstId, replacementPath)], MachineId);
        Assert.Equal("Renamed", edited.Name);
        Assert.Equal(secondPath, edited.FolderPath);
        Assert.Equal([secondId, firstId], edited.Folders.Select(folder => folder.Id));
        Assert.Equal(stored.CatalogRevision + 1, edited.CatalogRevision);
        var updated = await fixture.ContextRepository.ListWorkspacesAsync(stored.Id);
        Assert.False(Assert.Single(updated, workspace => workspace.Id == created.WorkspaceId).IsActive);
        Assert.True(Assert.Single(updated, workspace => workspace.Id == manual.Id).IsActive);
        Assert.Equal(oldSecondary.Id, Assert.Single(updated, workspace => workspace.RootPath == secondPath).Id);
        Assert.Equal(oldSecondary.Id, Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(stored.Id)).WorkspaceId);
        Assert.Contains(await fixture.ContextRepository.ListMemoriesAsync(stored.Id), memory => memory.Id == history.Id);

        var unbound = await fixture.Synchronizer.UpdateProjectAsync(stored.Id, edited.CatalogRevision, edited.Name, [], MachineId);
        Assert.Empty(unbound.Folders);
        Assert.Equal(string.Empty, unbound.FolderPath);
        Assert.Null(Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(stored.Id)).WorkspaceId);
        Assert.Equal(unbound.Name, Assert.Single(await fixture.SidebarRepository.ListAsync()).Name);
        Assert.Equal(manual.Id, Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(stored.Id),
            workspace => workspace.IsActive).Id);
        Assert.Equal("no filesystem deletion", await File.ReadAllTextAsync(retainedFile));

        var rebound = await fixture.Synchronizer.UpdateProjectAsync(stored.Id, unbound.CatalogRevision, unbound.Name,
            [new(null, firstPath)], MachineId);
        Assert.True(Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(stored.Id),
            workspace => workspace.Id == created.WorkspaceId).IsActive);
        Assert.Equal(created.WorkspaceId, Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(stored.Id)).WorkspaceId);
        await fixture.Synchronizer.UpdateProjectAsync(stored.Id, rebound.CatalogRevision, unbound.Name, [], MachineId);
        Assert.False(Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(stored.Id),
            workspace => workspace.Id == created.WorkspaceId).IsActive);
        Assert.Equal("no filesystem deletion", await File.ReadAllTextAsync(retainedFile));
    }

    [Fact]
    public async Task Folder_edits_are_compare_and_swap_and_duplicate_paths_do_not_partially_commit()
    {
        await using var fixture = await Fixture.CreateAsync();
        var primary = fixture.CreateDirectory("primary-concurrency");
        var taken = fixture.CreateDirectory("primary-conflict");
        await fixture.Synchronizer.CreateProjectAsync("Primary", primary, MachineId);
        await fixture.Synchronizer.CreateProjectAsync("Other", taken, MachineId);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync(), project => project.Name == "Primary");

        Task<InspirationProject> Edit(string name) => fixture.Synchronizer.UpdateProjectAsync(source.Id, source.CatalogRevision,
            name, [new(source.Folders[0].Id, primary)], MachineId);
        var attempts = await Task.WhenAll(Record.ExceptionAsync(() => Edit("Writer A")), Record.ExceptionAsync(() => Edit("Writer B")));
        Assert.Single(attempts, result => result is null);
        Assert.IsType<ProjectCatalogConflictException>(Assert.Single(attempts, result => result is not null));
        var after = Assert.Single(await fixture.SidebarRepository.ListAsync(), project => project.Id == source.Id);
        Assert.Equal(source.CatalogRevision + 1, after.CatalogRevision);
        Assert.Equal(after.Name, (await fixture.ContextRepository.GetProjectAsync(source.Id))?.Name);

        await Assert.ThrowsAsync<ProjectCatalogConflictException>(() => fixture.Synchronizer.UpdateProjectAsync(source.Id,
            after.CatalogRevision, "Must not persist", [new(null, taken), new(source.Folders[0].Id, primary)], MachineId));
        await Assert.ThrowsAsync<ProjectCatalogConflictException>(() => fixture.Synchronizer.UpdateProjectAsync(source.Id,
            after.CatalogRevision, "Must not duplicate", [new(null, primary), new(null, primary + Path.DirectorySeparatorChar)], MachineId));
        var final = Assert.Single(await fixture.SidebarRepository.ListAsync(), project => project.Id == source.Id);
        Assert.Equal(after.Name, final.Name);
        Assert.Equal(after.CatalogRevision, final.CatalogRevision);
        Assert.Equal(after.Folders, final.Folders);
    }

    [Fact]
    public async Task A_manual_workspace_matching_a_binding_is_not_deactivated_by_unbind()
    {
        await using var fixture = await Fixture.CreateAsync();
        var primary = fixture.CreateDirectory("primary-catalog");
        var second = fixture.CreateDirectory("already-manual");
        var created = await fixture.Synchronizer.CreateProjectAsync("Existing manual", primary, MachineId);
        var manual = await fixture.ContextRepository.RegisterWorkspaceAsync(created.ContextProjectId, MachineId, second);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync());
        var bound = await fixture.Synchronizer.UpdateProjectAsync(source.Id, source.CatalogRevision, source.Name,
            [new(source.Folders[0].Id, primary), new(null, second)], MachineId);
        var unbound = await fixture.Synchronizer.UpdateProjectAsync(source.Id, bound.CatalogRevision, source.Name,
            [new(source.Folders[0].Id, primary)], MachineId);
        Assert.Single(unbound.Folders);
        Assert.True(Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(source.Id),
            workspace => workspace.Id == manual.Id).IsActive);
    }

    [Fact]
    public async Task Missing_one_root_does_not_disable_active_secondary_or_manual_workspaces()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = fixture.CreateDirectory("removed-primary");
        var second = fixture.CreateDirectory("still-secondary");
        var created = await fixture.Synchronizer.CreateProjectAsync("Missing root", [first, second], MachineId);
        var manual = await fixture.ContextRepository.RegisterWorkspaceAsync(
            created.ContextProjectId, MachineId, fixture.CreateDirectory("other-local"));
        Directory.Delete(first);

        var outcome = await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        Assert.NotEmpty(outcome.Warnings ?? []);
        var workspaces = await fixture.ContextRepository.ListWorkspacesAsync(created.ContextProjectId);
        Assert.False(Assert.Single(workspaces, workspace => workspace.Id == created.WorkspaceId).IsActive);
        Assert.True(Assert.Single(workspaces, workspace => workspace.RootPath == second).IsActive);
        Assert.True(Assert.Single(workspaces, workspace => workspace.Id == manual.Id).IsActive);
        Assert.Null(Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(created.ContextProjectId)).WorkspaceId);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync());
        var renamed = await fixture.Synchronizer.UpdateProjectAsync(source.Id, source.CatalogRevision, "Still bound",
            source.Folders.Select(folder => new ProjectFolderEdit(folder.Id, folder.FolderPath)).ToArray(), MachineId);
        Assert.Equal(first, renamed.FolderPath);
        Directory.CreateDirectory(first);
        await fixture.Synchronizer.SynchronizeAllAsync(MachineId);
        Assert.Equal(created.WorkspaceId,
            Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(created.ContextProjectId)).WorkspaceId);
    }

    [Fact]
    public async Task Exact_secondary_path_sync_checks_the_authorized_project_and_does_not_follow_descendants()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = fixture.CreateDirectory("scope-primary");
        var second = fixture.CreateDirectory("scope-secondary");
        var child = Directory.CreateDirectory(Path.Combine(second, "not-a-workspace")).FullName;
        var selected = await fixture.Synchronizer.CreateProjectAsync("Selected", [first, second], MachineId);
        var other = await fixture.CreateSidebarProjectAsync("Auth Other");
        var secondary = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(selected.ContextProjectId),
            workspace => workspace.RootPath == second);

        var rejected = await fixture.Synchronizer.SynchronizeWorkspacePathAsync(MachineId, second, other.Id);
        var descendant = await fixture.Synchronizer.SynchronizeWorkspacePathAsync(MachineId, child, selected.ContextProjectId);
        Assert.Empty(rejected.ActiveWorkspaceIds ?? []);
        Assert.Empty(descendant.ActiveWorkspaceIds ?? []);
        await fixture.ContextRepository.SetWorkspaceActiveAsync(secondary.Id, false);
        var accepted = await fixture.Synchronizer.SynchronizeWorkspacePathAsync(MachineId, second, selected.ContextProjectId);
        Assert.Equal([secondary.Id], accepted.ActiveWorkspaceIds);
        Assert.Equal([selected.ContextProjectId], accepted.SyncedProjectIds);
        Assert.Equal(selected.WorkspaceId, Assert.Single(await fixture.ContextRepository.ListWorkstreamsAsync(selected.ContextProjectId)).WorkspaceId);
    }

    [Fact]
    public async Task Project_mcp_does_not_reactivate_an_inactive_secondary_root()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = fixture.CreateDirectory("mcp-primary");
        var second = fixture.CreateDirectory("mcp-secondary");
        var created = await fixture.Synchronizer.CreateProjectAsync("MCP scoped", [first, second], Environment.MachineName);
        var secondary = Assert.Single(await fixture.ContextRepository.ListWorkspacesAsync(created.ContextProjectId),
            workspace => workspace.RootPath == second);
        await fixture.ContextRepository.SetWorkspaceActiveAsync(secondary.Id, false);
        var tokenService = new ProjectContextCredentialService();
        var (raw, keyHash) = tokenService.GenerateCredential(unbound: true);
        await fixture.ContextRepository.CreateUnboundCredentialAsync("fixture", keyHash,
            ProjectContextScopes.DefaultScopes, "synthetic-envelope", null, default);

        var configuration = await fixture.CreateMcpRuntimeAsync();
        await using var provider = new ServiceCollection()
            .AddSingleton(configuration)
            .AddSingleton<IProjectContextRepository>(fixture.ContextRepository)
            .BuildServiceProvider();
        var tools = new ProjectContextTools(new ProjectContextService(fixture.ContextRepository), repository: fixture.ContextRepository);

        async Task<ModelContextProtocol.Protocol.CallToolResult> Open(string key)
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Request.Path = "/mcp/project-memory";
            context.Request.Headers.Authorization = "Bearer " + key;
            ModelContextProtocol.Protocol.CallToolResult? payload = null;
            await ProjectContextMcpAccessFilter.HandleMcpRequestAsync(context, async () =>
            {
                payload = await tools.OpenContextAsync(workspacePath: second);
            });
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            return Assert.IsType<ModelContextProtocol.Protocol.CallToolResult>(payload);
        }

        CheckError(await Open(raw), "workspace_not_registered");
        Assert.False((await fixture.ContextRepository.GetWorkspaceAsync(secondary.Id))!.IsActive);
        await fixture.ContextRepository.SetWorkspaceActiveAsync(secondary.Id, true);
        var payload = JsonSerializer.Deserialize<ProjectContextOpenResponse>(ToolText(await Open(raw)));
        Assert.NotNull(payload);
        Assert.Equal(secondary.Id, payload.WorkspaceId);
        Assert.Equal(created.InspirationProjectId, payload.ProjectId);
        Assert.NotEmpty(payload.SessionId);
    }

    private static string ToolText(ModelContextProtocol.Protocol.CallToolResult result) =>
        Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(result.Content)).Text;

    private static void CheckError(ModelContextProtocol.Protocol.CallToolResult result, string code)
    {
        Assert.True(result.IsError == true);
        using var json = JsonDocument.Parse(ToolText(result));
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("guidance").GetString()));
    }

    [Fact]
    public async Task Unbound_mcp_can_select_project_but_never_reuses_or_reassigns_its_sessions()
    {
        await using var fixture = await Fixture.CreateAsync();
        var repo = fixture.ContextRepository;
        var a = await repo.CreateProjectAsync("Fixture A");
        var b = await repo.CreateProjectAsync("Fixture B");
        var shared = fixture.CreateDirectory("shared-on-two-machines");
        var wa = await repo.RegisterWorkspaceAsync(a.Id, "machine-one", shared);
        var wb = await repo.RegisterWorkspaceAsync(b.Id, "machine-two", shared);
        var service = new ProjectContextCredentialService();
        var (raw, hash) = service.GenerateCredential(unbound: true);
        var (other, otherHash) = service.GenerateCredential(unbound: true);
        var (old, oldHash) = service.GenerateCredential();
        await repo.CreateUnboundCredentialAsync("unbound", hash, ProjectContextScopes.DefaultScopes, "synthetic", null, default);
        await repo.CreateUnboundCredentialAsync("second unbound", otherHash, ProjectContextScopes.DefaultScopes, "synthetic", null, default);
        await repo.CreateCredentialAsync(a.Id, "old bound fixture", oldHash, ProjectContextScopes.DefaultScopes);
        var configuration = await fixture.CreateMcpRuntimeAsync();
        await using var provider = new ServiceCollection().AddSingleton(configuration)
            .AddSingleton<IProjectContextRepository>(repo).BuildServiceProvider();
        var tools = new ProjectContextTools(new ProjectContextService(repo), repository: repo);
        async Task<ModelContextProtocol.Protocol.CallToolResult> Call(string key, Func<Task<ModelContextProtocol.Protocol.CallToolResult>> action)
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Response.Body = new MemoryStream();
            context.Request.Path = "/mcp/project-memory";
            context.Request.Headers.Authorization = "Bearer " + key;
            ModelContextProtocol.Protocol.CallToolResult? result = null;
            await ProjectContextMcpAccessFilter.HandleMcpRequestAsync(context, async () => result = await action());
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            return Assert.IsType<ModelContextProtocol.Protocol.CallToolResult>(result);
        }

        Assert.Equal(2, (await repo.ResolveRegisteredWorkspacesAsync(null, shared, null, default)).Count);
        CheckError(await Call(raw, () => tools.OpenContextAsync(workspacePath: shared)), "workspace_ambiguous");
        CheckError(await Call(raw, () => tools.OpenContextAsync(workspaceId: wa.Id, projectId: b.Id)), "workspace_not_registered");
        var one = JsonSerializer.Deserialize<ProjectContextOpenResponse>(ToolText(await Call(raw,
            () => tools.OpenContextAsync(workspacePath: shared, projectId: a.Id, clientSessionKey: "one"))))!;
        Assert.Equal(a.Id, one.ProjectId);
        CheckError(await Call(raw, () => tools.OpenContextAsync(workspaceId: wb.Id, clientSessionKey: "one")), "scope_mismatch");
        var two = JsonSerializer.Deserialize<ProjectContextOpenResponse>(ToolText(await Call(raw,
            () => tools.OpenContextAsync(workspaceId: wb.Id, clientSessionKey: "two"))))!;
        Assert.Equal(b.Id, two.ProjectId);
        CheckError(await Call(other, () => tools.SearchMemoriesAsync(one.SessionId, "synthetic")), "session_not_found");
        await Call(raw, () => tools.SearchMemoriesAsync(one.SessionId, "synthetic"));
        await repo.SetWorkspaceActiveAsync(wa.Id, false);
        CheckError(await Call(raw, () => tools.SearchMemoriesAsync(one.SessionId, "synthetic")), "session_not_found");
        await repo.UpdateProjectAsync(b.Id, b.Revision, null, null, isArchived: true);
        CheckError(await Call(raw, () => tools.SearchMemoriesAsync(two.SessionId, "synthetic")), "session_not_found");

        foreach (var path in new[] { "/mcp", "/mcp/project-memory" })
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            await using var body = new MemoryStream();
            context.Response.Body = body;
            context.Request.Path = path;
            context.Request.Headers.Authorization = "Bearer " + old;
            await ProjectContextMcpAccessFilter.HandleMcpRequestAsync(context, () => throw new InvalidOperationException("Retired credential must not reach a handler."));
            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            Assert.Contains("legacy_project_credential_retired", System.Text.Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Conflict_with_independent_context_workspace_rolls_back_replaced_rows_and_project_rename()
    {
        await using var fixture = await Fixture.CreateAsync();
        var primary = fixture.CreateDirectory("late-conflict-primary");
        var taken = fixture.CreateDirectory("late-conflict-taken");
        var created = await fixture.Synchronizer.CreateProjectAsync("Atomic", primary, MachineId);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync());
        var independent = await fixture.ContextRepository.CreateProjectAsync("Independent");
        var reserved = await fixture.ContextRepository.RegisterWorkspaceAsync(independent.Id, MachineId, taken);

        await Assert.ThrowsAsync<ProjectCatalogConflictException>(() => fixture.Synchronizer.UpdateProjectAsync(
            source.Id, source.CatalogRevision, "Uncommitted", [new(source.Folders[0].Id, taken)], MachineId));

        var after = Assert.Single(await fixture.SidebarRepository.ListAsync());
        Assert.Equal(source.Name, after.Name);
        Assert.Equal(source.CatalogRevision, after.CatalogRevision);
        Assert.Equal(source.Folders, after.Folders);
        Assert.Equal(source.Name, (await fixture.ContextRepository.GetProjectAsync(created.ContextProjectId))!.Name);
        Assert.True((await fixture.ContextRepository.GetWorkspaceAsync(created.WorkspaceId))!.IsActive);
        Assert.True((await fixture.ContextRepository.GetWorkspaceAsync(reserved.Id))!.IsActive);
    }

    [Fact]
    public async Task Unbinding_preserves_an_independently_selected_default_focus()
    {
        await using var fixture = await Fixture.CreateAsync();
        var primary = fixture.CreateDirectory("owned-default-project");
        var created = await fixture.Synchronizer.CreateProjectAsync("Independent focus", primary, MachineId);
        var independent = await fixture.ContextRepository.RegisterWorkspaceAsync(created.ContextProjectId, MachineId,
            fixture.CreateDirectory("independent-focus-root"));
        var manuallySelected = await fixture.ContextRepository.CreateWorkstreamAsync(created.ContextProjectId,
            "My custom default", "Preserve my workspace", "Development", ["manual"], ["No reassignment"],
            workspaceId: independent.Id);
        var context = (await fixture.ContextRepository.GetProjectAsync(created.ContextProjectId))!;
        await fixture.ContextRepository.UpdateProjectAsync(context.Id, context.Revision, null, manuallySelected.Id);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync());
        var unbound = await fixture.Synchronizer.UpdateProjectAsync(source.Id, source.CatalogRevision, source.Name, [], MachineId);
        await fixture.Synchronizer.UpdateProjectAsync(source.Id, unbound.CatalogRevision, source.Name,
            [new(null, fixture.CreateDirectory("rebind-independent-focus"))], MachineId);

        Assert.Equal(manuallySelected.Id, (await fixture.ContextRepository.GetProjectAsync(created.ContextProjectId))!.DefaultWorkstreamId);
        var preserved = (await fixture.ContextRepository.GetWorkstreamAsync(manuallySelected.Id))!;
        Assert.Equal(independent.Id, preserved.WorkspaceId);
        Assert.Equal(manuallySelected.Revision, preserved.Revision);
    }

    [Fact]
    public async Task Reattaching_a_primary_does_not_overwrite_focus_edited_after_catalog_detaches_it()
    {
        await using var fixture = await Fixture.CreateAsync();
        var primary = fixture.CreateDirectory("detach-root");
        var created = await fixture.Synchronizer.CreateProjectAsync("Edited focus", primary, MachineId);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync());
        var unbound = await fixture.Synchronizer.UpdateProjectAsync(source.Id, source.CatalogRevision, source.Name, [], MachineId);
        var detached = (await fixture.ContextRepository.GetWorkstreamAsync(created.WorkstreamId))!;
        Assert.Null(detached.WorkspaceId);
        var customized = await fixture.ContextRepository.UpdateWorkstreamAsync(detached.Id, detached.Revision,
            objective: "Intentionally project-wide work");
        await fixture.Synchronizer.UpdateProjectAsync(source.Id, unbound.CatalogRevision, source.Name,
            [new(null, primary)], MachineId);

        var stillDetached = (await fixture.ContextRepository.GetWorkstreamAsync(detached.Id))!;
        Assert.Null(stillDetached.WorkspaceId);
        Assert.Equal(customized.Revision, stillDetached.Revision);
        Assert.Equal(customized.Objective, stillDetached.Objective);
    }

    [Fact]
    public async Task Concurrent_catalog_detach_rejects_the_stale_manual_edit_and_its_audit_event()
    {
        await using var fixture = await Fixture.CreateAsync();
        var primary = fixture.CreateDirectory("workstream-cas-primary");
        var created = await fixture.Synchronizer.CreateProjectAsync("Concurrent focus", primary, MachineId);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync());
        var original = (await fixture.ContextRepository.GetWorkstreamAsync(created.WorkstreamId))!;
        var pauseManualSave = new PauseWorkstreamSave(original.Id);
        var independentWriter = fixture.CreateIndependentContextRepository(pauseManualSave);

        var manual = independentWriter.UpdateWorkstreamAsync(original.Id, original.Revision,
            objective: "Stale manual intent");
        try
        {
            await pauseManualSave.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.Synchronizer.UpdateProjectAsync(source.Id, source.CatalogRevision, source.Name, [], MachineId);
        }
        finally
        {
            pauseManualSave.Resume.TrySetResult();
        }

        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => manual);
        Assert.Contains("Revision conflict", conflict.Message, StringComparison.Ordinal);
        Assert.IsType<DbUpdateConcurrencyException>(conflict.InnerException);
        var detached = (await fixture.ContextRepository.GetWorkstreamAsync(original.Id))!;
        Assert.Equal(original.Revision + 1, detached.Revision);
        Assert.Equal(original.Objective, detached.Objective);
        Assert.Null(detached.WorkspaceId);
        await using var verify = fixture.CreateDbContext();
        Assert.False(await verify.ProjectContextEvents.AnyAsync(row => row.EntityId == original.Id &&
            row.EventType == "WorkstreamUpdated"));
    }

    private sealed class PauseWorkstreamSave(string workstreamId) : SaveChangesInterceptor
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<ProjectContextWorkstreamRow>()
                .Any(row => row.State == EntityState.Modified && row.Entity.Id == workstreamId) == true)
            {
                Ready.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Down_keeps_only_the_primary_binding_and_deactivates_owned_secondary_workspaces()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = fixture.CreateDirectory("downgrade-secondary");
        var promoted = fixture.CreateDirectory("downgrade-primary");
        var manualPath = fixture.CreateDirectory("downgrade-manual");
        var created = await fixture.Synchronizer.CreateProjectAsync("Downgrade projection", [first, promoted], MachineId);
        var manual = await fixture.ContextRepository.RegisterWorkspaceAsync(created.ContextProjectId, MachineId, manualPath);
        var source = Assert.Single(await fixture.SidebarRepository.ListAsync());
        await fixture.Synchronizer.UpdateProjectAsync(source.Id, source.CatalogRevision, source.Name,
            [new(source.Folders[1].Id, promoted), new(source.Folders[0].Id, first)], MachineId);

        await using var db = fixture.CreateDbContext();
        const string previousMigration = "202611290055_GatewayConfigurationRevision";
        var previousName = db.Database.GetService<IMigrationsIdGenerator>().GetName(previousMigration);
        await db.Database.GetService<IMigrator>().MigrateAsync(previousName);
        Assert.Equal(previousMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await db.Database.OpenConnectionAsync();
        await using var check = db.Database.GetDbConnection().CreateCommand();
        check.CommandText = "SELECT FolderPath FROM inspiration_project_bindings;";
        Assert.Equal(promoted, await check.ExecuteScalarAsync());
        check.CommandText = "SELECT Id, RootPath FROM project_context_workspaces WHERE IsActive = 1 ORDER BY RootPath;";
        await using var reader = await check.ExecuteReaderAsync();
        var ids = new List<string>();
        var roots = new List<string>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
            roots.Add(reader.GetString(1));
        }
        Assert.DoesNotContain(created.WorkspaceId, ids);
        Assert.Contains(manual.Id, ids);
        Assert.Equal([manualPath, promoted], roots);
        Assert.True(Directory.Exists(first));
    }

    [Fact]
    public async Task Migration_keeps_effective_legacy_binding_even_if_offline_and_keeps_unbound_empty()
    {
        await using var fixture = await Fixture.CreateAsync(initializeCurrent: false);
        var old = fixture.CreateDirectory("prior-alias");
        var fallback = fixture.CreateDirectory("legacy-project-fallback");
        var unavailable = Path.Combine(old, "offline-removable-folder");
        var now = DateTime.UtcNow;
        var manuallyRegisteredAt = now.AddMinutes(-1);
        var manualPath = fixture.CreateDirectory("legacy-manual-workspace");
        await using (var db = fixture.CreateDbContext())
        {
            const string previousMigration = "202611290055_GatewayConfigurationRevision";
            // Existing migration IDs pre-date EF's fourteen-digit timestamp format.
            var previousName = db.Database.GetService<IMigrationsIdGenerator>().GetName(previousMigration);
            await db.Database.GetService<IMigrator>().MigrateAsync(previousName);
            Assert.Equal(previousMigration, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inspiration_projects (Id, Name, FolderPath, NormalizedFolderPath, CreatedAtUtc, SortOrder)
                VALUES ('legacy-bound', 'Legacy binding', {old}, {old.ToUpperInvariant()}, {now}, 0),
                    ('legacy-unbound', 'No folder', '', 'unbound://legacy-unbound', {now}, 1),
                    ('legacy-fallback', 'Old project only', {fallback}, {fallback.ToUpperInvariant()}, {now}, 2),
                    ('legacy-independent', 'Manually registered', {manualPath}, {manualPath.ToUpperInvariant()}, {now}, 3);
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inspiration_project_bindings (ProjectId, FolderPath, NormalizedFolderPath, BoundAtUtc)
                VALUES ('legacy-bound', {unavailable}, {unavailable.ToUpperInvariant()}, {now});
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inspiration_project_context_links
                    (InspirationProjectId, ContextProjectId, ContextWorkspaceId, IsSourceDeleted, CreatedAtUtc, UpdatedAtUtc)
                VALUES ('legacy-bound', 'legacy-bound', 'legacy-workspace', 0, {now}, {now}),
                    ('legacy-fallback', 'legacy-fallback', 'matching-workspace', 0, {now}, {now}),
                    ('legacy-independent', 'legacy-independent', 'manual-workspace', 0, {now}, {now});
                INSERT INTO project_context_workspaces
                    (Id, ProjectId, MachineId, RootPath, NormalizedRootPath, IsActive, CreatedAtUtc, UpdatedAtUtc)
                VALUES ('legacy-workspace', 'legacy-bound', {MachineId}, {old}, {old.ToUpperInvariant()}, 1, {now}, {now}),
                    ('matching-workspace', 'legacy-fallback', {MachineId}, {fallback}, {fallback.ToUpperInvariant()}, 1, {now}, {now}),
                    ('manual-workspace', 'legacy-independent', {MachineId}, {manualPath}, {manualPath.ToUpperInvariant()}, 1, {manuallyRegisteredAt}, {now});
                INSERT INTO project_context_projects (Id, Name, Revision, DefaultWorkstreamId, IsArchived, CreatedAtUtc, UpdatedAtUtc)
                VALUES ('legacy-bound', 'Legacy binding', 1, 'legacy-built-in', 0, {now}, {now}),
                    ('legacy-independent', 'Manually registered', 1, 'manual-lookalike', 0, {now}, {now});
                INSERT INTO project_context_workstreams
                    (Id, ProjectId, Title, Objective, Phase, ScopeJson, AcceptanceCriteriaJson, WorkspaceId, Revision, Status, CreatedAtUtc, UpdatedAtUtc)
                VALUES ('legacy-built-in', 'legacy-bound', 'Main Development', 'Active focus for Legacy binding',
                    'Development', '["general"]', '["Focused verification complete","Changes documented"]',
                    'legacy-workspace', 1, {(int)ProjectContextWorkstreamStatus.Active}, {now}, {now}),
                    ('manual-lookalike', 'legacy-independent', 'Main Development', 'Active focus for Manually registered',
                    'Development', '["general"]', '["Focused verification complete","Changes documented"]',
                    'manual-workspace', 1, {(int)ProjectContextWorkstreamStatus.Active}, {now}, {now});
                INSERT INTO project_context_events
                    (ProjectId, WorkstreamId, EventType, EntityId, EntityRevision, PayloadJson, CreatedAtUtc)
                VALUES ('legacy-independent', 'manual-lookalike', 'WorkstreamCreated', 'manual-lookalike', 1, {JsonSerializer.Serialize(new { origin = "manual" })}, {now});
                """);
        }
        await fixture.InitializeAsync();
        var rows = await fixture.SidebarRepository.ListAsync();
        var bound = Assert.Single(rows, row => row.Id == "legacy-bound");
        var unbound = Assert.Single(rows, row => row.Id == "legacy-unbound");
        var oldRow = Assert.Single(rows, row => row.Id == "legacy-fallback");
        Assert.Equal(unavailable, bound.FolderPath);
        var binding = Assert.Single(bound.Folders);
        Assert.False(string.IsNullOrWhiteSpace(binding.Id));
        Assert.Equal(1, bound.CatalogRevision);
        Assert.Equal(string.Empty, unbound.FolderPath);
        Assert.Empty(unbound.Folders);
        Assert.Equal(fallback, Assert.Single(oldRow.Folders).FolderPath);
        await using var verify = fixture.CreateDbContext();
        var persisted = Assert.Single(await verify.InspirationProjectBindings.AsNoTracking()
            .Where(item => item.ProjectId == "legacy-bound").ToListAsync());
        Assert.Null(persisted.ContextWorkspaceId);
        var matching = await verify.InspirationProjectBindings.AsNoTracking()
            .SingleAsync(item => item.ProjectId == "legacy-fallback");
        Assert.Equal("matching-workspace", matching.ContextWorkspaceId);
        var manual = await verify.InspirationProjectBindings.AsNoTracking()
            .SingleAsync(item => item.ProjectId == "legacy-independent");
        Assert.Null(manual.ContextWorkspaceId);
        Assert.True((await verify.ProjectContextWorkspaces.FindAsync("legacy-workspace"))!.IsCatalogManaged);
        Assert.False((await verify.ProjectContextWorkspaces.FindAsync("manual-workspace"))!.IsCatalogManaged);
        var link = (await verify.InspirationProjectContextLinks.FindAsync("legacy-bound"))!;
        Assert.Equal("legacy-workspace", link.ContextWorkspaceId);
        Assert.Equal("legacy-built-in", link.CatalogDefaultWorkstreamId);
        Assert.Null((await verify.InspirationProjectContextLinks.FindAsync("legacy-independent"))!.CatalogDefaultWorkstreamId);
        Assert.Equal(binding.Id, Assert.Single(
            (await fixture.SidebarRepository.ListAsync()).Single(row => row.Id == "legacy-bound").Folders).Id);

        await fixture.Synchronizer.SynchronizeProjectAsync("legacy-bound", MachineId);
        Assert.Null((await fixture.ContextRepository.GetWorkstreamAsync("legacy-built-in"))!.WorkspaceId);
        Assert.False((await fixture.ContextRepository.GetWorkspaceAsync("legacy-workspace"))!.IsActive);
        var manualSource = Assert.Single(rows, row => row.Id == "legacy-independent");
        await fixture.Synchronizer.UpdateProjectAsync(manualSource.Id, manualSource.CatalogRevision, manualSource.Name, [], MachineId);
        Assert.Equal("manual-workspace", (await fixture.ContextRepository.GetWorkstreamAsync("manual-lookalike"))!.WorkspaceId);
        Assert.True((await fixture.ContextRepository.GetWorkspaceAsync("manual-workspace"))!.IsActive);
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

        public static async Task<Fixture> CreateAsync(bool initializeCurrent = true)
        {
            var root = Path.Combine(Path.GetTempPath(), "LLMGateway.CatalogSynchronizer", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var databaseInitializer = new SqliteGatewayConfigurationRepository(directories);
            if (initializeCurrent) await databaseInitializer.InitializeAsync();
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

        public SqliteProjectContextRepository CreateIndependentContextRepository(IInterceptor interceptor)
            => new(new DbContextOptionsBuilder<GatewayDbContext>(_options).AddInterceptors(interceptor).Options);

        public Task InitializeAsync() => _databaseInitializer.InitializeAsync();

        public async Task<GatewayRuntimeConfiguration> CreateMcpRuntimeAsync()
        {
            await _databaseInitializer.SetAppSettingAsync("Mcp.Enabled", "true");
            var protector = new FixtureSecretProtector();
            var snapshots = new GatewayRuntimeSnapshotStore(new HttpContextAccessor());
            var runtime = new GatewayRuntimeConfiguration(
                _databaseInitializer, new LocalApiKeyService(), protector, NullLogger<GatewayRuntimeConfiguration>.Instance,
                new JsonFileDevelopmentConfigurationStore(Path.Combine(_root, "legacy.json"), protector),
                new SearchQuotaManager(), new CodexOAuthRuntimeConfiguration(
                    new ConfigurationBuilder().Build(), _databaseInitializer, protector,
                    NullLogger<CodexOAuthRuntimeConfiguration>.Instance, snapshots), snapshots);
            await runtime.ReloadAsync();
            return runtime;
        }

        private sealed class FixtureSecretProtector : IReversibleSecretProtector
        {
            public string Protect(string value) => value;
            public string Unprotect(string value) => value;
        }

        public ValueTask DisposeAsync()
        {
            var databasePath = Path.GetFullPath(_directories.GetFilePath("gateway.db"));
            using var connection = new SqliteConnection($"Data Source={databasePath}");
            SqliteConnection.ClearPool(connection);
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
