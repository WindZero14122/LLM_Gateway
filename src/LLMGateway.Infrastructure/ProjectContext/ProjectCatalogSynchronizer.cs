using System.Text.Json;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static LLMGateway.Infrastructure.Persistence.SqliteInspirationProjectRepository;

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

    /// <summary>Creates a sidebar project and all its workspace bindings atomically.</summary>
    public Task<ProjectCatalogCreateResult> CreateProjectAsync(
        string name,
        string rootPath,
        string machineId,
        CancellationToken cancellationToken = default)
        => CreateProjectAsync(name, [rootPath], machineId, cancellationToken);

    public async Task<ProjectCatalogCreateResult> CreateProjectAsync(
        string name,
        IReadOnlyList<string> folderPaths,
        string machineId,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = NormalizeName(name);
        machineId = NormalizeMachineId(machineId);
        ArgumentNullException.ThrowIfNull(folderPaths);
        if (folderPaths.Count == 0)
            throw new ArgumentException("At least one folder is required to create a project.", nameof(folderPaths));
        var paths = NormalizeEdits(folderPaths.Select(path => new ProjectFolderEdit(null, path)).ToArray());

        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var row = new InspirationProjectRow
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = normalizedName,
            CreatedAtUtc = now,
            SortOrder = checked((await db.InspirationProjects.Select(item => (int?)item.SortOrder)
                .MaxAsync(cancellationToken).ConfigureAwait(false) ?? -1) + 1)
        };
        var bindings = await ValidateEditsAsync(db, row.Id, [], paths, now, cancellationToken).ConfigureAwait(false);
        SetPrimaryFolder(row, bindings[0]);
        db.InspirationProjects.Add(row);
        db.InspirationProjectBindings.AddRange(bindings);

        var state = new Reconciliation();
        var link = await ReconcileAsync(db, row, bindings, machineId, now, state, cancellationToken).ConfigureAwait(false);
        var project = await FindContextProjectAsync(db, link, cancellationToken).ConfigureAwait(false);
        if (state.ActiveWorkspaceIds.Count != bindings.Count || link.ContextWorkspaceId is null || project.DefaultWorkstreamId is null)
            throw new InvalidOperationException("One or more project folders became inaccessible; no project was created.");

        await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectCatalogCreateResult(row.Id, link.ContextProjectId, link.ContextWorkspaceId, project.DefaultWorkstreamId);
    }

    /// <summary>Atomically saves the complete local binding order and project name.</summary>
    public async Task<InspirationProject> UpdateProjectAsync(
        string projectId,
        long expectedRevision,
        string name,
        IReadOnlyList<ProjectFolderEdit> folders,
        string machineId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedRevision, 1);
        var normalizedName = NormalizeName(name);
        machineId = NormalizeMachineId(machineId);
        var paths = NormalizeEdits(folders);

        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await LoadProjectAsync(db, projectId, cancellationToken).ConfigureAwait(false);
        if (row.CatalogRevision != expectedRevision)
            throw new ProjectCatalogConflictException("The project changed; reload it and try again.");

        var now = DateTime.UtcNow;
        var state = new Reconciliation();
        var previous = await LoadBindingsAsync(db, projectId, cancellationToken).ConfigureAwait(false);
        var desired = await ValidateEditsAsync(db, projectId, previous, paths, now, cancellationToken).ConfigureAwait(false);
        var folderChanged = !previous.Select(item => (item.Id, item.FolderPath))
            .SequenceEqual(desired.Select(item => (item.Id, item.FolderPath)));

        if (!folderChanged) desired = previous;
        else
        {
            // Remove and reinsert under the same SQLite transaction to allow path swaps
            // without violating the unique index during an intermediate UPDATE.
            db.InspirationProjectBindings.RemoveRange(previous);
            await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
            db.InspirationProjectBindings.AddRange(desired);
        }

        if (row.Name != normalizedName || folderChanged)
            row.CatalogRevision = checked(row.CatalogRevision + 1);
        row.Name = normalizedName;
        SetPrimaryFolder(row, desired.FirstOrDefault());
        var link = await ReconcileAsync(db, row, desired, machineId, now, state, cancellationToken).ConfigureAwait(false);
        if (link.IsSourceDeleted) throw new ProjectCatalogConflictException("The project was removed and cannot be edited.");

        var previousPaths = previous.Select(item => item.NormalizedFolderPath).ToHashSet(StringComparer.Ordinal);
        if (desired.Any(item => !previousPaths.Contains(item.NormalizedFolderPath) &&
                !state.ActiveWorkspacePathKeys.Contains(item.NormalizedFolderPath)))
            throw new InvalidOperationException("A new folder became inaccessible; no edit was saved.");

        await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row, desired);
    }

    /// <summary>Imports all current sidebar projects and reconciles their folder bindings.</summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeAllAsync(
        string machineId,
        CancellationToken cancellationToken = default)
    {
        machineId = NormalizeMachineId(machineId);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var projects = await db.InspirationProjects.OrderBy(project => project.SortOrder).ThenBy(project => project.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var bindings = await db.InspirationProjectBindings.OrderBy(binding => binding.SortOrder).ThenBy(binding => binding.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var bindingsByProject = bindings.ToLookup(binding => binding.ProjectId, StringComparer.Ordinal);
        var state = new Reconciliation();
        var now = DateTime.UtcNow;
        foreach (var project in projects)
        {
            var projectBindings = bindingsByProject[project.Id].ToArray();
            SetPrimaryFolder(project, projectBindings.FirstOrDefault());
            await ReconcileAsync(db, project, projectBindings, machineId, now, state, cancellationToken).ConfigureAwait(false);
        }

        var projectIds = projects.Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
        var links = await db.InspirationProjectContextLinks.Where(link => !link.IsSourceDeleted)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var link in links.Where(link => !projectIds.Contains(link.InspirationProjectId)))
            await ArchiveContextProjectAsync(db, link, now, state.Changes, cancellationToken).ConfigureAwait(false);

        await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return state.ToResult();
    }

    /// <summary>Reconciles one sidebar project after its folder bindings change.</summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeProjectAsync(
        string inspirationProjectId,
        string machineId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inspirationProjectId);
        machineId = NormalizeMachineId(machineId);
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.InspirationProjects.FindAsync([inspirationProjectId], cancellationToken).ConfigureAwait(false);
        var state = new Reconciliation();
        var now = DateTime.UtcNow;
        if (row is null)
        {
            var link = await db.InspirationProjectContextLinks.FindAsync([inspirationProjectId], cancellationToken).ConfigureAwait(false);
            if (link is not null && !link.IsSourceDeleted)
                await ArchiveContextProjectAsync(db, link, now, state.Changes, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var bindings = await LoadBindingsAsync(db, row.Id, cancellationToken).ConfigureAwait(false);
            SetPrimaryFolder(row, bindings.FirstOrDefault());
            await ReconcileAsync(db, row, bindings, machineId, now, state, cancellationToken).ConfigureAwait(false);
        }

        await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return state.ToResult();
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

    /// <summary>Legacy API replaces only the primary path and reconciles all existing bindings.</summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeWorkspaceAsync(
        string inspirationProjectId,
        string machineId,
        string rootPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inspirationProjectId);
        machineId = NormalizeMachineId(machineId);
        var fullPath = NormalizeFolderPath(rootPath);
        ValidateNewFolder(fullPath);

        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await LoadProjectAsync(db, inspirationProjectId, cancellationToken).ConfigureAwait(false);
        var bindings = await LoadBindingsAsync(db, row.Id, cancellationToken).ConfigureAwait(false);
        var pathKey = NormalizeFolderPathKey(fullPath);
        var now = DateTime.UtcNow;
        await EnsureFolderAvailableAsync(db, row.Id, fullPath, pathKey, cancellationToken).ConfigureAwait(false);
        if (bindings.Skip(1).Any(binding => binding.NormalizedFolderPath == pathKey))
            throw DuplicateFolderPath(fullPath);

        if (bindings.Count == 0)
        {
            var added = NewBinding(row.Id, fullPath, 0, now);
            bindings.Add(added);
            db.InspirationProjectBindings.Add(added);
            row.CatalogRevision = checked(row.CatalogRevision + 1);
        }
        else if (!string.Equals(bindings[0].FolderPath, fullPath, StringComparison.Ordinal))
        {
            if (bindings[0].NormalizedFolderPath != pathKey) bindings[0].ContextWorkspaceId = null;
            bindings[0].FolderPath = fullPath;
            bindings[0].NormalizedFolderPath = pathKey;
            bindings[0].BoundAtUtc = now;
            row.CatalogRevision = checked(row.CatalogRevision + 1);
        }

        var state = new Reconciliation();
        SetPrimaryFolder(row, bindings[0]);
        await ReconcileAsync(db, row, bindings, machineId, now, state, cancellationToken).ConfigureAwait(false);
        if (!state.ActiveWorkspacePathKeys.Contains(pathKey))
            throw new InvalidOperationException("The replacement project folder could not be synchronized.");
        await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return state.ToResult();
    }

    /// <summary>Reconciles only the exact local folder requested within the authorized project.</summary>
    public async Task<ProjectCatalogSyncResult> SynchronizeWorkspacePathAsync(
        string machineId,
        string rootPath,
        string? authorizedProjectId = null,
        CancellationToken cancellationToken = default)
    {
        machineId = NormalizeMachineId(machineId);
        var pathKey = NormalizeFolderPathKey(NormalizeFolderPath(rootPath));
        await _databaseInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var candidate = await db.InspirationProjectBindings.SingleOrDefaultAsync(binding =>
            binding.NormalizedFolderPath == pathKey &&
            (authorizedProjectId == null || binding.ProjectId == authorizedProjectId),
            cancellationToken).ConfigureAwait(false);
        var state = new Reconciliation();
        if (candidate is not null)
        {
            var project = await LoadProjectAsync(db, candidate.ProjectId, cancellationToken).ConfigureAwait(false);
            await ReconcileAsync(db, project, [candidate], machineId, DateTime.UtcNow, state, cancellationToken,
                exactPathOnly: true).ConfigureAwait(false);
            await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return state.ToResult();
    }

    private static async Task<InspirationProjectContextLinkRow> ReconcileAsync(
        GatewayDbContext db,
        InspirationProjectRow source,
        IReadOnlyList<InspirationProjectBindingRow> bindings,
        string machineId,
        DateTime now,
        Reconciliation state,
        CancellationToken cancellationToken,
        bool exactPathOnly = false)
    {
        var link = await db.InspirationProjectContextLinks.FindAsync([source.Id], cancellationToken).ConfigureAwait(false);
        ProjectContextProjectRow contextProject;
        if (link is null)
        {
            var existingProject = await db.ProjectContextProjects.FindAsync([source.Id], cancellationToken).ConfigureAwait(false);
            contextProject = existingProject ?? new ProjectContextProjectRow
            {
                Id = source.Id,
                Name = source.Name,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            if (existingProject is null)
            {
                db.ProjectContextProjects.Add(contextProject);
                state.Changes.Add(ProjectCatalogSyncChange.Imported);
            }
            link = new InspirationProjectContextLinkRow
            {
                InspirationProjectId = source.Id,
                ContextProjectId = contextProject.Id,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.InspirationProjectContextLinks.Add(link);
        }
        else
        {
            contextProject = await FindContextProjectAsync(db, link, cancellationToken).ConfigureAwait(false);
        }

        if (link.IsSourceDeleted)
        {
            await ArchiveContextProjectAsync(db, link, now, state.Changes, cancellationToken).ConfigureAwait(false);
            state.Warnings.Add($"Sidebar project {source.Id} has a deletion tombstone and was not reactivated.");
            return link;
        }

        state.SyncedProjectIds.Add(source.Id);
        if (contextProject.IsArchived || contextProject.Name != source.Name)
        {
            if (contextProject.IsArchived) state.Changes.Add(ProjectCatalogSyncChange.WorkspaceReactivated);
            contextProject.IsArchived = false;
            contextProject.Name = source.Name;
            contextProject.Revision++;
            contextProject.UpdatedAtUtc = now;
        }

        var activeBindingKeys = new HashSet<string>(StringComparer.Ordinal);
        ProjectContextWorkspaceRow? primaryWorkspace = null;
        var previousPrimaryId = link.ContextWorkspaceId;
        foreach (var binding in bindings)
        {
            var workspace = await db.ProjectContextWorkspaces
                .FirstOrDefaultAsync(row => row.MachineId == machineId && row.NormalizedRootPath == binding.NormalizedFolderPath,
                    cancellationToken).ConfigureAwait(false);
            binding.ContextWorkspaceId = workspace is { IsCatalogManaged: true } &&
                workspace.ProjectId == link.ContextProjectId ? workspace.Id : null;
            var probe = ProjectPathPolicy.ResolveForEnumeration(binding.FolderPath, string.Empty);
            if (!probe.Allowed)
            {
                state.Warnings.Add($"{source.Name}: {probe.Message ?? "Workspace root is unavailable."}");
                if (workspace is { IsCatalogManaged: true } && workspace.ProjectId == link.ContextProjectId)
                    SetInactive(workspace, now, state.Changes);
                continue;
            }
            if (workspace is not null && workspace.ProjectId != link.ContextProjectId)
                throw new ProjectCatalogConflictException("This folder is registered to another project's workspace.");

            if (workspace is null)
            {
                workspace = new ProjectContextWorkspaceRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    ProjectId = link.ContextProjectId,
                    MachineId = machineId,
                    RootPath = binding.FolderPath,
                    NormalizedRootPath = binding.NormalizedFolderPath,
                    IsCatalogManaged = true,
                    IsActive = true,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                db.ProjectContextWorkspaces.Add(workspace);
                state.Changes.Add(ProjectCatalogSyncChange.WorkspaceRegistered);
            }
            else if (!workspace.IsActive)
            {
                if (!workspace.IsCatalogManaged)
                {
                    state.Warnings.Add($"{source.Name}: A matching independent workspace is inactive.");
                    continue;
                }
                workspace.IsActive = true;
                workspace.UpdatedAtUtc = now;
                state.Changes.Add(ProjectCatalogSyncChange.WorkspaceReactivated);
            }

            binding.ContextWorkspaceId = workspace.IsCatalogManaged ? workspace.Id : null;
            activeBindingKeys.Add(binding.NormalizedFolderPath);
            state.ActiveWorkspacePathKeys.Add(binding.NormalizedFolderPath);
            state.ActiveWorkspaceIds.Add(workspace.Id);
            if (binding.SortOrder == 0) primaryWorkspace = workspace;
        }

        if (!exactPathOnly)
        {
            var managedWorkspaces = await db.ProjectContextWorkspaces
                .Where(row => row.ProjectId == link.ContextProjectId && row.MachineId == machineId &&
                              row.IsActive && row.IsCatalogManaged)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var workspace in managedWorkspaces.Where(row => !activeBindingKeys.Contains(row.NormalizedRootPath)))
                SetInactive(workspace, now, state.Changes);
        }

        string? primaryId = primaryWorkspace?.Id;
        if (primaryId is not null)
        {
            link.ContextWorkspaceId = primaryId;
            if (!string.Equals(previousPrimaryId, primaryId, StringComparison.Ordinal)) link.UpdatedAtUtc = now;
        }

        // A secondary-only request can initialize a project-wide focus but cannot move
        // its existing primary association. Full reconciliation owns detach/rebind.
        var reconcilesPrimary = !exactPathOnly || bindings.Any(binding => binding.SortOrder == 0);
        await ReconcileDefaultWorkstreamAsync(db, contextProject, link, previousPrimaryId, primaryId,
            activeBindingKeys.Count > 0, reconcilesPrimary, now, cancellationToken).ConfigureAwait(false);
        return link;
    }

    private static async Task ReconcileDefaultWorkstreamAsync(
        GatewayDbContext db,
        ProjectContextProjectRow contextProject,
        InspirationProjectContextLinkRow link,
        string? previousPrimaryId,
        string? primaryId,
        bool hasActiveBinding,
        bool reconcilePrimary,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var defaultWorkstream = contextProject.DefaultWorkstreamId is null ? null :
            await db.ProjectContextWorkstreams.FirstOrDefaultAsync(
                row => row.Id == contextProject.DefaultWorkstreamId && row.ProjectId == contextProject.Id,
                cancellationToken).ConfigureAwait(false);
        defaultWorkstream ??= await db.ProjectContextWorkstreams
            .FirstOrDefaultAsync(row => row.ProjectId == contextProject.Id && row.Title == DefaultWorkstreamTitle,
                cancellationToken).ConfigureAwait(false);

        if (defaultWorkstream is null)
        {
            if (!hasActiveBinding) return;
            defaultWorkstream = new ProjectContextWorkstreamRow
            {
                Id = Guid.NewGuid().ToString("N"),
                ProjectId = contextProject.Id,
                Title = DefaultWorkstreamTitle,
                Objective = $"Active focus for {contextProject.Name}",
                Phase = "Development",
                ScopeJson = JsonSerializer.Serialize(new[] { "general" }),
                AcceptanceCriteriaJson = JsonSerializer.Serialize(new[] { "Focused verification complete", "Changes documented" }),
                WorkspaceId = primaryId,
                Revision = 1,
                Status = (int)ProjectContextWorkstreamStatus.Active,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.ProjectContextWorkstreams.Add(defaultWorkstream);
            link.CatalogDefaultWorkstreamId = defaultWorkstream.Id;
            link.CatalogDetachedWorkstreamRevision = primaryId is null ? defaultWorkstream.Revision : null;
            link.UpdatedAtUtc = now;
        }
        else if (reconcilePrimary && defaultWorkstream.Id == link.CatalogDefaultWorkstreamId &&
            defaultWorkstream.Status == (int)ProjectContextWorkstreamStatus.Active)
        {
            var matchesLastPrimary = previousPrimaryId is not null &&
                string.Equals(defaultWorkstream.WorkspaceId, previousPrimaryId, StringComparison.Ordinal);
            var canReattach = defaultWorkstream.WorkspaceId is null &&
                link.CatalogDetachedWorkstreamRevision == defaultWorkstream.Revision;
            if (!string.Equals(defaultWorkstream.WorkspaceId, primaryId, StringComparison.Ordinal) &&
                (matchesLastPrimary || canReattach))
            {
                defaultWorkstream.WorkspaceId = primaryId;
                defaultWorkstream.Revision++;
                defaultWorkstream.UpdatedAtUtc = now;
                link.CatalogDetachedWorkstreamRevision = primaryId is null ? defaultWorkstream.Revision : null;
                link.UpdatedAtUtc = now;
            }
            else if (!canReattach && link.CatalogDetachedWorkstreamRevision is not null)
            {
                link.CatalogDetachedWorkstreamRevision = null;
                link.UpdatedAtUtc = now;
            }
        }

        if (contextProject.DefaultWorkstreamId != defaultWorkstream.Id)
        {
            contextProject.DefaultWorkstreamId = defaultWorkstream.Id;
            if (db.Entry(contextProject).State != EntityState.Added) contextProject.Revision++;
            contextProject.UpdatedAtUtc = now;
        }
    }

    private static void SetInactive(ProjectContextWorkspaceRow workspace, DateTime now,
        ICollection<ProjectCatalogSyncChange> changes)
    {
        if (!workspace.IsActive) return;
        workspace.IsActive = false;
        workspace.UpdatedAtUtc = now;
        changes.Add(ProjectCatalogSyncChange.WorkspaceDeactivated);
    }

    internal static async Task ArchiveDeletedSourceAsync(
        GatewayDbContext db, string projectId, DateTime now, CancellationToken cancellationToken)
    {
        var link = await db.InspirationProjectContextLinks.FindAsync([projectId], cancellationToken).ConfigureAwait(false);
        if (link is not null && !link.IsSourceDeleted)
            await ArchiveContextProjectAsync(db, link, now, [], cancellationToken).ConfigureAwait(false);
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

    private static string NormalizeMachineId(string machineId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        var value = machineId.Trim();
        if (value.Length > 128)
            throw new ArgumentException("Machine ID cannot exceed 128 characters.", nameof(machineId));
        return value;
    }

    private static IReadOnlyList<ProjectFolderEdit> NormalizeEdits(IReadOnlyList<ProjectFolderEdit> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        if (folders.Count > 64)
            throw new ArgumentException("A project supports at most 64 folder bindings.", nameof(folders));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ProjectFolderEdit>(folders.Count);
        foreach (var edit in folders)
        {
            ArgumentNullException.ThrowIfNull(edit);
            var fullPath = NormalizeFolderPath(edit.FolderPath);
            if (!keys.Add(NormalizeFolderPathKey(fullPath)))
                throw DuplicateFolderPath(fullPath);
            if (edit.Id is not null && !ids.Add(edit.Id))
                throw new ArgumentException("Each folder binding can appear only once.", nameof(folders));
            result.Add(new ProjectFolderEdit(edit.Id, fullPath));
        }
        return result;
    }

    private static async Task<List<InspirationProjectBindingRow>> ValidateEditsAsync(
        GatewayDbContext db,
        string projectId,
        IReadOnlyList<InspirationProjectBindingRow> old,
        IReadOnlyList<ProjectFolderEdit> edits,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var byId = old.ToDictionary(binding => binding.Id, StringComparer.Ordinal);
        var oldPaths = old.Select(binding => binding.NormalizedFolderPath).ToHashSet(StringComparer.Ordinal);
        var result = new List<InspirationProjectBindingRow>(edits.Count);
        foreach (var edit in edits)
        {
            var key = NormalizeFolderPathKey(edit.FolderPath);
            InspirationProjectBindingRow? previous = null;
            if (edit.Id is not null && !byId.TryGetValue(edit.Id, out previous))
                throw new ProjectCatalogConflictException("A folder binding changed or does not belong to this project. Reload and try again.");
            await EnsureFolderAvailableAsync(db, projectId, edit.FolderPath, key, cancellationToken).ConfigureAwait(false);
            if (!oldPaths.Contains(key)) ValidateNewFolder(edit.FolderPath);
            var next = NewBinding(projectId, edit.FolderPath, result.Count, now);
            if (previous is not null)
            {
                next.Id = previous.Id;
                if (previous.NormalizedFolderPath == key)
                {
                    next.BoundAtUtc = previous.BoundAtUtc;
                    next.ContextWorkspaceId = previous.ContextWorkspaceId;
                }
            }
            result.Add(next);
        }
        return result;
    }

    private static async Task<InspirationProjectRow> LoadProjectAsync(
        GatewayDbContext db, string projectId, CancellationToken cancellationToken)
        => await db.InspirationProjects.FindAsync([projectId], cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The sidebar project does not exist.");

    private static async Task<ProjectContextProjectRow> FindContextProjectAsync(
        GatewayDbContext db, InspirationProjectContextLinkRow link, CancellationToken cancellationToken)
        => await db.ProjectContextProjects.FindAsync([link.ContextProjectId], cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The mapped project-context project was not found.");

    private sealed class Reconciliation
    {
        public List<ProjectCatalogSyncChange> Changes { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<string> ActiveWorkspaceIds { get; } = [];
        public HashSet<string> ActiveWorkspacePathKeys { get; } = new(StringComparer.Ordinal);
        public List<string> SyncedProjectIds { get; } = [];

        public ProjectCatalogSyncResult ToResult()
            => new(Changes, Warnings.Count == 0 ? null : Warnings, ActiveWorkspaceIds, SyncedProjectIds);
    }
}
