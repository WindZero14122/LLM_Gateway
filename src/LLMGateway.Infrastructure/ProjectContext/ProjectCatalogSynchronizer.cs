using System.Text.Json;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.ProjectContext;

/// <summary>
/// Reconciles sidebar projects into the project-context aggregate without
/// merging their separate tables. The sidebar ID is the durable identity.
/// </summary>
public sealed class ProjectCatalogSynchronizer
{
    private const string DefaultWorkstreamTitle = "Main Development";
    private readonly DbContextOptions<GatewayDbContext> _options;
    private readonly SqliteGatewayConfigurationRepository _databaseInitializer;

    public ProjectCatalogSynchronizer(
        IDataDirectoryProvider directories,
        SqliteGatewayConfigurationRepository databaseInitializer)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _databaseInitializer = databaseInitializer ?? throw new ArgumentNullException(nameof(databaseInitializer));
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={Path.GetFullPath(directories.GetFilePath("gateway.db"))}")
            .Options;
    }

    internal ProjectCatalogSynchronizer(
        DbContextOptions<GatewayDbContext> options,
        SqliteGatewayConfigurationRepository databaseInitializer)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _databaseInitializer = databaseInitializer ?? throw new ArgumentNullException(nameof(databaseInitializer));
    }

    /// <summary>
    /// Creates the sidebar project and its project-context aggregate in one
    /// SQLite transaction so a failure cannot leave a one-sided project.
    /// </summary>
    public async Task<ProjectCatalogCreateResult> CreateProjectAsync(
        string name,
        string rootPath,
        string machineId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        var normalizedName = name.Trim();
        if (normalizedName.Length > 256)
            throw new ArgumentException("Project name cannot exceed 256 characters.", nameof(name));
        var normalizedRoot = NormalizePath(rootPath);
        if (!Directory.Exists(normalizedRoot))
            throw new DirectoryNotFoundException($"Project folder does not exist: {normalizedRoot}");
        var normalizedPath = NormalizePathKey(normalizedRoot);

        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await db.InspirationProjects.AnyAsync(row => row.NormalizedFolderPath == normalizedPath, cancellationToken).ConfigureAwait(false) ||
            await db.InspirationProjectBindings.AnyAsync(row => row.NormalizedFolderPath == normalizedPath, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"This folder is already registered as an inspiration project: {normalizedRoot}");
        }

        var maxSortOrder = await db.InspirationProjects.Select(row => (int?)row.SortOrder)
            .MaxAsync(cancellationToken).ConfigureAwait(false) ?? -1;
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid().ToString("N");
        var workspace = new ProjectContextWorkspaceRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            MachineId = machineId.Trim(),
            RootPath = normalizedRoot,
            NormalizedRootPath = normalizedPath,
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var workstream = new ProjectContextWorkstreamRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            Title = DefaultWorkstreamTitle,
            Objective = $"Active focus for {normalizedName}",
            Phase = "Development",
            ScopeJson = JsonSerializer.Serialize(new[] { "general" }),
            AcceptanceCriteriaJson = JsonSerializer.Serialize(new[] { "Focused verification complete", "Changes documented" }),
            WorkspaceId = workspace.Id,
            Revision = 1,
            Status = (int)ProjectContextWorkstreamStatus.Active,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        db.InspirationProjects.Add(new InspirationProjectRow
        {
            Id = projectId,
            Name = normalizedName,
            FolderPath = normalizedRoot,
            NormalizedFolderPath = normalizedPath,
            CreatedAtUtc = now,
            SortOrder = checked(maxSortOrder + 1)
        });
        db.InspirationProjectBindings.Add(new InspirationProjectBindingRow
        {
            ProjectId = projectId,
            FolderPath = normalizedRoot,
            NormalizedFolderPath = normalizedPath,
            BoundAtUtc = now
        });
        db.ProjectContextProjects.Add(new ProjectContextProjectRow
        {
            Id = projectId,
            Name = normalizedName,
            Revision = 1,
            DefaultWorkstreamId = workstream.Id,
            IsArchived = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        db.ProjectContextWorkspaces.Add(workspace);
        db.ProjectContextWorkstreams.Add(workstream);
        db.InspirationProjectContextLinks.Add(new InspirationProjectContextLinkRow
        {
            InspirationProjectId = projectId,
            ContextProjectId = projectId,
            ContextWorkspaceId = workspace.Id,
            IsSourceDeleted = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectCatalogCreateResult(projectId, projectId, workspace.Id, workstream.Id);
    }

    /// <summary>Imports all current sidebar projects and reconciles their folder bindings.</summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeAllAsync(
        string machineId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var sidebarProjects = await LoadSidebarProjectsAsync(db, cancellationToken).ConfigureAwait(false);
        var links = await db.InspirationProjectContextLinks.ToDictionaryAsync(
            link => link.InspirationProjectId,
            StringComparer.Ordinal,
            cancellationToken).ConfigureAwait(false);
        var changes = new List<ProjectCatalogSyncChange>();
        var warnings = new List<string>();
        var activeWorkspaceIds = new List<string>();
        var syncedProjectIds = new List<string>();
        var now = DateTime.UtcNow;

        foreach (var project in sidebarProjects)
        {
            await ReconcileSidebarProjectAsync(
                db, project, links, machineId.Trim(), now, changes, warnings, activeWorkspaceIds,
                syncedProjectIds,
                cancellationToken).ConfigureAwait(false);
        }

        foreach (var link in links.Values.Where(link => !link.IsSourceDeleted &&
                     sidebarProjects.All(project => project.Id != link.InspirationProjectId)))
        {
            await ArchiveContextProjectAsync(db, link, now, changes, cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectCatalogSyncResult(
            changes,
            warnings.Count == 0 ? null : warnings,
            activeWorkspaceIds,
            syncedProjectIds);
    }

    /// <summary>Reconciles one sidebar project after its folder binding changes.</summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeProjectAsync(
        string inspirationProjectId,
        string machineId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inspirationProjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var projects = await LoadSidebarProjectsAsync(db, cancellationToken).ConfigureAwait(false);
        var project = projects.FirstOrDefault(item => item.Id == inspirationProjectId);
        var link = await db.InspirationProjectContextLinks.FindAsync([inspirationProjectId], cancellationToken).ConfigureAwait(false);
        var changes = new List<ProjectCatalogSyncChange>();
        var warnings = new List<string>();
        var activeWorkspaceIds = new List<string>();
        var syncedProjectIds = new List<string>();
        var now = DateTime.UtcNow;

        if (project is null)
        {
            if (link is not null && !link.IsSourceDeleted)
                await ArchiveContextProjectAsync(db, link, now, changes, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var links = new Dictionary<string, InspirationProjectContextLinkRow>(StringComparer.Ordinal);
            if (link is not null) links[inspirationProjectId] = link;
            await ReconcileSidebarProjectAsync(
                db, project, links, machineId.Trim(), now, changes, warnings, activeWorkspaceIds,
                syncedProjectIds,
                cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectCatalogSyncResult(
            changes,
            warnings.Count == 0 ? null : warnings,
            activeWorkspaceIds,
            syncedProjectIds);
    }

    /// <summary>Creates the project-context side of a new sidebar project.</summary>
    public Task<ProjectCatalogSyncResult> SynchronizeCreatedAsync(
        string inspirationProjectId,
        string machineId,
        CancellationToken cancellationToken = default)
        => SynchronizeProjectAsync(inspirationProjectId, machineId, cancellationToken);

    /// <summary>Archives the context project after the sidebar source was removed.</summary>
    public async Task<InspirationProjectDeletionResult> DeleteSidebarProjectAsync(
        string inspirationProjectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inspirationProjectId);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var deletion = await SqliteInspirationProjectRepository.DeleteAndArchiveAsync(
            db, inspirationProjectId, cancellationToken).ConfigureAwait(false);
        if (!deletion.ProjectDeleted)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deletion;
        }
        var link = await db.InspirationProjectContextLinks.FindAsync(
            [inspirationProjectId], cancellationToken).ConfigureAwait(false);
        if (link is not null && !link.IsSourceDeleted)
            await ArchiveContextProjectAsync(
                db, link, DateTime.UtcNow, [], cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deletion;
    }

    /// <summary>Archives the context project after the sidebar source was removed.</summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeDeletedAsync(
        string inspirationProjectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inspirationProjectId);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var link = await db.InspirationProjectContextLinks.FindAsync([inspirationProjectId], cancellationToken).ConfigureAwait(false);
        var changes = new List<ProjectCatalogSyncChange>();
        if (link is not null && !link.IsSourceDeleted)
            await ArchiveContextProjectAsync(db, link, DateTime.UtcNow, changes, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectCatalogSyncResult(changes, ActiveWorkspaceIds: Array.Empty<string>());
    }

    /// <summary>
    /// Reconciles one folder binding. A missing mapping is created from the
    /// new path in the same transaction, never from the stale sidebar row.
    /// </summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeWorkspaceAsync(
        string inspirationProjectId,
        string machineId,
        string rootPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inspirationProjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var projects = await LoadSidebarProjectsAsync(db, cancellationToken).ConfigureAwait(false);
        var source = projects.FirstOrDefault(project => project.Id == inspirationProjectId)
            ?? throw new KeyNotFoundException($"Sidebar project {inspirationProjectId} was not found.");
        var sidebarProjectRow = await db.InspirationProjects
            .FirstOrDefaultAsync(project => project.Id == inspirationProjectId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Sidebar project {inspirationProjectId} was not found.");
        var normalizedRootPath = NormalizePath(rootPath);
        var normalizedPath = NormalizePathKey(rootPath);
        var pathProbe = ProjectPathPolicy.ResolveForEnumeration(normalizedRootPath, string.Empty);
        if (!pathProbe.Allowed)
            throw new InvalidOperationException(pathProbe.Message ?? "Workspace root is not accessible.");
        var existingWorkspace = await db.ProjectContextWorkspaces
            .FirstOrDefaultAsync(workspace => workspace.MachineId == machineId.Trim() &&
                                              workspace.NormalizedRootPath == normalizedPath,
                cancellationToken).ConfigureAwait(false);
        if (existingWorkspace is not null && existingWorkspace.ProjectId != source.Id)
            throw new InvalidOperationException($"Workspace at {rootPath} is already bound to project {existingWorkspace.ProjectId}.");

        var link = await db.InspirationProjectContextLinks.FindAsync([inspirationProjectId], cancellationToken).ConfigureAwait(false);
        var changes = new List<ProjectCatalogSyncChange>();
        var warnings = new List<string>();
        var activeWorkspaceIds = new List<string>();
        var syncedProjectIds = new List<string>();
        var now = DateTime.UtcNow;
        if (link is null)
        {
            var links = new Dictionary<string, InspirationProjectContextLinkRow>(StringComparer.Ordinal);
            var reboundSource = source with { FolderPath = normalizedRootPath };
            await ReconcileSidebarProjectAsync(
                db, reboundSource, links, machineId.Trim(), now, changes, warnings, activeWorkspaceIds,
                syncedProjectIds,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (link.IsSourceDeleted)
                throw new InvalidOperationException(
                    $"Sidebar project {inspirationProjectId} was deleted and cannot be rebound.");
            await ReconcileWorkspaceAsync(
                db, link, rootPath, machineId.Trim(), now, changes, warnings, activeWorkspaceIds,
                cancellationToken).ConfigureAwait(false);
            syncedProjectIds.Add(link.ContextProjectId);
        }

        if (warnings.Count > 0 ||
            activeWorkspaceIds.Count == 0 ||
            syncedProjectIds.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ProjectCatalogSyncResult(
                Array.Empty<ProjectCatalogSyncChange>(),
                warnings.Count == 0 ? ["Workspace root was not synchronized."] : warnings,
                Array.Empty<string>(),
                Array.Empty<string>());
        }

        sidebarProjectRow.FolderPath = normalizedRootPath;
        sidebarProjectRow.NormalizedFolderPath = normalizedPath;
        var binding = await db.InspirationProjectBindings.FindAsync([inspirationProjectId], cancellationToken).ConfigureAwait(false);
        if (binding is null)
        {
            db.InspirationProjectBindings.Add(new InspirationProjectBindingRow
            {
                ProjectId = inspirationProjectId,
                FolderPath = normalizedRootPath,
                NormalizedFolderPath = normalizedPath,
                BoundAtUtc = now
            });
        }
        else
        {
            binding.FolderPath = normalizedRootPath;
            binding.NormalizedFolderPath = normalizedPath;
            binding.BoundAtUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectCatalogSyncResult(
            changes,
            warnings.Count == 0 ? null : warnings,
            activeWorkspaceIds,
            syncedProjectIds);
    }

    /// <summary>
    /// Imports or refreshes only the sidebar project whose normalized folder
    /// matches the requested root on this machine. Unrelated broken projects
    /// must not prevent a fresh Harness from opening its own workspace.
    /// </summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeWorkspacePathAsync(
        string machineId,
        string rootPath,
        string? authorizedProjectId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var normalizedRoot = NormalizePath(rootPath);
        var normalizedPath = NormalizePathKey(normalizedRoot);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var projects = await LoadSidebarProjectsAsync(db, cancellationToken).ConfigureAwait(false);
        var candidates = string.IsNullOrWhiteSpace(authorizedProjectId)
            ? projects
            : projects.Where(project => string.Equals(project.Id, authorizedProjectId, StringComparison.Ordinal)).ToArray();
        var matches = candidates.Where(project => NormalizePathKey(project.FolderPath) == normalizedPath).Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException($"More than one sidebar project is bound to {normalizedRoot}.");

        var changes = new List<ProjectCatalogSyncChange>();
        var warnings = new List<string>();
        var activeWorkspaceIds = new List<string>();
        var syncedProjectIds = new List<string>();
        var now = DateTime.UtcNow;
        if (matches.Length == 1)
        {
            var project = matches[0];
            var link = await db.InspirationProjectContextLinks.FindAsync([project.Id], cancellationToken).ConfigureAwait(false);
            var links = new Dictionary<string, InspirationProjectContextLinkRow>(StringComparer.Ordinal);
            if (link is not null) links[project.Id] = link;
            await ReconcileSidebarProjectAsync(
                db, project, links, machineId.Trim(), now, changes, warnings, activeWorkspaceIds,
                syncedProjectIds,
                cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ProjectCatalogSyncResult(
            changes,
            warnings.Count == 0 ? null : warnings,
            activeWorkspaceIds,
            syncedProjectIds);
    }

    private static async Task<IReadOnlyList<SidebarProjectSnapshot>> LoadSidebarProjectsAsync(
        GatewayDbContext db,
        CancellationToken cancellationToken)
    {
        var projects = await db.InspirationProjects.AsNoTracking()
            .OrderBy(project => project.SortOrder).ThenBy(project => project.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var bindings = await db.InspirationProjectBindings.AsNoTracking()
            .ToDictionaryAsync(binding => binding.ProjectId, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        return projects.Select(project => new SidebarProjectSnapshot(
            project.Id,
            project.Name,
            bindings.TryGetValue(project.Id, out var binding) ? binding.FolderPath : project.FolderPath)).ToArray();
    }

    private static async Task ReconcileSidebarProjectAsync(
        GatewayDbContext db,
        SidebarProjectSnapshot source,
        IDictionary<string, InspirationProjectContextLinkRow> links,
        string machineId,
        DateTime now,
        ICollection<ProjectCatalogSyncChange> changes,
        ICollection<string> warnings,
        ICollection<string> activeWorkspaceIds,
        ICollection<string> syncedProjectIds,
        CancellationToken cancellationToken)
    {
        if (!links.TryGetValue(source.Id, out var link))
        {
            var contextProject = await db.ProjectContextProjects
                .FirstOrDefaultAsync(project => project.Id == source.Id, cancellationToken).ConfigureAwait(false);
            if (contextProject is null)
            {
                contextProject = new ProjectContextProjectRow
                {
                    Id = source.Id,
                    Name = source.Name,
                    Revision = 1,
                    IsArchived = false,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                db.ProjectContextProjects.Add(contextProject);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                changes.Add(ProjectCatalogSyncChange.Imported);
            }
            else if (contextProject.IsArchived)
            {
                contextProject.IsArchived = false;
                contextProject.Revision++;
                contextProject.UpdatedAtUtc = now;
                changes.Add(ProjectCatalogSyncChange.WorkspaceReactivated);
            }

            link = new InspirationProjectContextLinkRow
            {
                InspirationProjectId = source.Id,
                ContextProjectId = contextProject.Id,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.InspirationProjectContextLinks.Add(link);
            links[source.Id] = link;
        }

        var contextProjectForLink = await db.ProjectContextProjects
            .FirstOrDefaultAsync(project => project.Id == link.ContextProjectId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Mapped project-context project {link.ContextProjectId} was not found.");

        if (link.IsSourceDeleted)
        {
            await ArchiveContextProjectAsync(db, link, now, changes, cancellationToken).ConfigureAwait(false);
            warnings.Add($"Sidebar project {source.Id} has a deletion tombstone and was not reactivated.");
            return;
        }

        syncedProjectIds.Add(source.Id);

        if (contextProjectForLink.IsArchived)
        {
            contextProjectForLink.IsArchived = false;
            contextProjectForLink.Revision++;
            contextProjectForLink.UpdatedAtUtc = now;
            changes.Add(ProjectCatalogSyncChange.WorkspaceReactivated);
        }
        if (contextProjectForLink.Name != source.Name)
        {
            contextProjectForLink.Name = source.Name;
            contextProjectForLink.Revision++;
            contextProjectForLink.UpdatedAtUtc = now;
        }

        link.IsSourceDeleted = false;
        link.UpdatedAtUtc = now;
        await ReconcileWorkspaceAsync(
            db, link, source.FolderPath, machineId, now, changes, warnings, activeWorkspaceIds,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReconcileWorkspaceAsync(
        GatewayDbContext db,
        InspirationProjectContextLinkRow link,
        string rootPath,
        string machineId,
        DateTime now,
        ICollection<ProjectCatalogSyncChange> changes,
        ICollection<string> warnings,
        ICollection<string> activeWorkspaceIds,
        CancellationToken cancellationToken)
    {
        var normalizedRoot = NormalizePath(rootPath);
        var normalizedPath = NormalizePathKey(normalizedRoot);
        var contextProject = await db.ProjectContextProjects
            .FirstOrDefaultAsync(project => project.Id == link.ContextProjectId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Mapped project-context project {link.ContextProjectId} was not found.");

        var pathProbe = ProjectPathPolicy.ResolveForEnumeration(normalizedRoot, string.Empty);
        if (!pathProbe.Allowed)
        {
            warnings.Add($"{contextProject.Name}: {pathProbe.Message ?? "workspace root is not accessible"}");
            foreach (var staleWorkspace in await db.ProjectContextWorkspaces
                         .Where(row => row.ProjectId == contextProject.Id && row.IsActive)
                         .ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                staleWorkspace.IsActive = false;
                staleWorkspace.UpdatedAtUtc = now;
                changes.Add(ProjectCatalogSyncChange.WorkspaceDeactivated);
            }
            return;
        }

        var workspace = await db.ProjectContextWorkspaces
            .FirstOrDefaultAsync(row => row.MachineId == machineId && row.NormalizedRootPath == normalizedPath,
                cancellationToken).ConfigureAwait(false);
        if (workspace is not null && workspace.ProjectId != contextProject.Id)
            throw new InvalidOperationException($"Workspace at {rootPath} is already bound to project {workspace.ProjectId}.");

        if (workspace is null)
        {
            workspace = new ProjectContextWorkspaceRow
            {
                Id = Guid.NewGuid().ToString("N"),
                ProjectId = contextProject.Id,
                MachineId = machineId,
                RootPath = NormalizePath(rootPath),
                NormalizedRootPath = normalizedPath,
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.ProjectContextWorkspaces.Add(workspace);
            changes.Add(ProjectCatalogSyncChange.WorkspaceRegistered);
        }
        else if (!workspace.IsActive)
        {
            workspace.IsActive = true;
            workspace.UpdatedAtUtc = now;
            changes.Add(ProjectCatalogSyncChange.WorkspaceReactivated);
        }

        var previousWorkspaceId = link.ContextWorkspaceId;
        if (!string.IsNullOrWhiteSpace(previousWorkspaceId) &&
            !string.Equals(previousWorkspaceId, workspace.Id, StringComparison.Ordinal))
        {
            var previousWorkspace = await db.ProjectContextWorkspaces
                .FirstOrDefaultAsync(row => row.Id == previousWorkspaceId &&
                                            row.ProjectId == contextProject.Id &&
                                            row.IsActive,
                    cancellationToken).ConfigureAwait(false);
            if (previousWorkspace is not null)
            {
                previousWorkspace.IsActive = false;
                previousWorkspace.UpdatedAtUtc = now;
                changes.Add(ProjectCatalogSyncChange.WorkspaceDeactivated);
            }
        }

        if (link.ContextWorkspaceId != workspace.Id)
        {
            link.ContextWorkspaceId = workspace.Id;
            link.UpdatedAtUtc = now;
        }
        activeWorkspaceIds.Add(workspace.Id);

        var defaultWorkstream = contextProject.DefaultWorkstreamId is null
            ? null
            : await db.ProjectContextWorkstreams.FirstOrDefaultAsync(
                row => row.Id == contextProject.DefaultWorkstreamId && row.ProjectId == contextProject.Id,
                cancellationToken).ConfigureAwait(false);
        if (defaultWorkstream is null)
        {
            defaultWorkstream = await db.ProjectContextWorkstreams
                .FirstOrDefaultAsync(row => row.ProjectId == contextProject.Id && row.Title == DefaultWorkstreamTitle,
                    cancellationToken).ConfigureAwait(false);
        }
        if (defaultWorkstream is null)
        {
            defaultWorkstream = new ProjectContextWorkstreamRow
            {
                Id = Guid.NewGuid().ToString("N"),
                ProjectId = contextProject.Id,
                Title = DefaultWorkstreamTitle,
                Objective = $"Active focus for {contextProject.Name}",
                Phase = "Development",
                ScopeJson = JsonSerializer.Serialize(new[] { "general" }),
                AcceptanceCriteriaJson = JsonSerializer.Serialize(new[] { "Focused verification complete", "Changes documented" }),
                WorkspaceId = workspace.Id,
                Revision = 1,
                Status = (int)ProjectContextWorkstreamStatus.Active,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.ProjectContextWorkstreams.Add(defaultWorkstream);
        }
        else if (!string.IsNullOrWhiteSpace(previousWorkspaceId) &&
                 string.Equals(defaultWorkstream.WorkspaceId, previousWorkspaceId, StringComparison.Ordinal))
        {
            // Move only the focus owned by the rebound worktree. A focus that
            // belongs to another worktree stays attached to that worktree.
            defaultWorkstream.WorkspaceId = workspace.Id;
            defaultWorkstream.Revision++;
            defaultWorkstream.UpdatedAtUtc = now;
        }

        if (contextProject.DefaultWorkstreamId != defaultWorkstream.Id)
        {
            contextProject.DefaultWorkstreamId = defaultWorkstream.Id;
            contextProject.Revision++;
            contextProject.UpdatedAtUtc = now;
        }
    }

    private static async Task ArchiveContextProjectAsync(
        GatewayDbContext db,
        InspirationProjectContextLinkRow link,
        DateTime now,
        ICollection<ProjectCatalogSyncChange> changes,
        CancellationToken cancellationToken)
    {
        var project = await db.ProjectContextProjects
            .FirstOrDefaultAsync(row => row.Id == link.ContextProjectId, cancellationToken).ConfigureAwait(false);
        if (project is not null && !project.IsArchived)
        {
            project.IsArchived = true;
            project.Revision++;
            project.UpdatedAtUtc = now;
            changes.Add(ProjectCatalogSyncChange.WorkspaceDeactivated);
        }
        foreach (var workspace in await db.ProjectContextWorkspaces
                     .Where(row => row.ProjectId == link.ContextProjectId && row.IsActive)
                     .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            workspace.IsActive = false;
            workspace.UpdatedAtUtc = now;
        }
        link.IsSourceDeleted = true;
        link.UpdatedAtUtc = now;
    }

    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static string NormalizePathKey(string path) => NormalizePath(path).ToUpperInvariant();

    private sealed record SidebarProjectSnapshot(string Id, string Name, string FolderPath);
}
