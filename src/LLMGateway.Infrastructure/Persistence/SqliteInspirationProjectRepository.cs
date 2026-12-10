using System.Text.Json;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>SQLite persistence for registered inspiration projects.</summary>
public sealed class SqliteInspirationProjectRepository : IInspirationProjectRepository
{
    public const string PendingAutoReviewIdsSettingKey = "Inspiration.AutoReview.PendingIds";

    private readonly DbContextOptions<GatewayDbContext> _options;
    private readonly SqliteGatewayConfigurationRepository _databaseInitializer;

    public SqliteInspirationProjectRepository(IDataDirectoryProvider directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _databaseInitializer = new SqliteGatewayConfigurationRepository(directories);
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
            .Options;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => _databaseInitializer.InitializeAsync(cancellationToken);

    public async Task<IReadOnlyList<InspirationProject>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var rows = await (
            from project in db.InspirationProjects.AsNoTracking()
            join binding in db.InspirationProjectBindings.AsNoTracking()
                on project.Id equals binding.ProjectId into projectBindings
            from binding in projectBindings.DefaultIfEmpty()
            orderby project.SortOrder, project.Name, project.Id, binding!.SortOrder, binding.Id
            select new { Project = project, Binding = binding })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.GroupBy(row => row.Project.Id, StringComparer.Ordinal)
            .Select(group => ToContract(group.First().Project,
                group.Select(row => row.Binding).OfType<InspirationProjectBindingRow>())).ToArray();
    }

    public async Task<InspirationProject> CreateAsync(
        string name,
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = NormalizeName(name);
        var fullPath = NormalizeFolderPath(folderPath);
        ValidateNewFolder(fullPath);
        var pathKey = NormalizeFolderPathKey(fullPath);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EnsureFolderAvailableAsync(db, null, fullPath, pathKey, cancellationToken).ConfigureAwait(false);
        var maxSortOrder = await db.InspirationProjects.Select(row => (int?)row.SortOrder)
            .MaxAsync(cancellationToken).ConfigureAwait(false) ?? -1;
        var row = new InspirationProjectRow
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = normalizedName,
            CreatedAtUtc = DateTime.UtcNow,
            SortOrder = checked(maxSortOrder + 1)
        };
        var binding = NewBinding(row.Id, fullPath, 0, row.CreatedAtUtc);
        SetPrimaryFolder(row, binding);
        db.InspirationProjects.Add(row);
        db.InspirationProjectBindings.Add(binding);
        await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row, [binding]);
    }

    public Task<InspirationProject> BindFolderAsync(
        string id,
        string folderPath,
        CancellationToken cancellationToken = default)
        => BindFolderAsync(id, folderPath, updateProjectRowPath: false, cancellationToken);

    /// <summary>Legacy API replaces only the primary binding; callers must reconcile its context separately.</summary>
    public async Task<InspirationProject> BindFolderAsync(
        string id,
        string folderPath,
        bool updateProjectRowPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var fullPath = NormalizeFolderPath(folderPath);
        ValidateNewFolder(fullPath);
        var pathKey = NormalizeFolderPathKey(fullPath);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.InspirationProjects.SingleOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The sidebar project does not exist.");
        var bindings = await LoadBindingsAsync(db, id, cancellationToken).ConfigureAwait(false);
        await EnsureFolderAvailableAsync(db, id, fullPath, pathKey, cancellationToken).ConfigureAwait(false);
        if (bindings.Skip(1).Any(binding => binding.NormalizedFolderPath == pathKey))
            throw DuplicateFolderPath(fullPath);

        var binding = bindings.FirstOrDefault();
        if (binding is null)
        {
            binding = NewBinding(id, fullPath, 0, DateTime.UtcNow);
            db.InspirationProjectBindings.Add(binding);
            bindings.Add(binding);
            row.CatalogRevision = checked(row.CatalogRevision + 1);
        }
        else if (!string.Equals(binding.FolderPath, fullPath, StringComparison.Ordinal))
        {
            if (binding.NormalizedFolderPath != pathKey) binding.ContextWorkspaceId = null;
            binding.FolderPath = fullPath;
            binding.NormalizedFolderPath = pathKey;
            binding.BoundAtUtc = DateTime.UtcNow;
            row.CatalogRevision = checked(row.CatalogRevision + 1);
        }

        if (updateProjectRowPath)
            SetPrimaryFolder(row, binding);

        await SaveCatalogAsync(db, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToContract(row, bindings);
    }

    public async Task<InspirationProjectDeletionResult> DeleteAndArchiveAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var result = await DeleteAndArchiveCoreAsync(db, id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Deletes sidebar rows on a caller-owned context. The caller remains
    /// responsible for committing the surrounding transaction.
    /// </summary>
    public static async Task<InspirationProjectDeletionResult> DeleteAndArchiveAsync(
        GatewayDbContext db,
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return await DeleteAndArchiveCoreAsync(db, id, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<InspirationProjectDeletionResult> DeleteAndArchiveCoreAsync(
        GatewayDbContext db,
        string id,
        CancellationToken cancellationToken)
    {

        var project = await db.InspirationProjects.SingleOrDefaultAsync(
            row => row.Id == id,
            cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return new InspirationProjectDeletionResult(false, Array.Empty<string>());
        }

        var workspaceId = InspirationWorkspace.ForProject(project.Id);
        var itemIds = await db.InspirationItems.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (itemIds.Count > 0)
        {
            var pendingSetting = await db.AppSettings.SingleOrDefaultAsync(
                setting => setting.Key == PendingAutoReviewIdsSettingKey,
                cancellationToken).ConfigureAwait(false);
            if (pendingSetting is not null)
            {
                string[] pendingIds;
                try
                {
                    pendingIds = JsonSerializer.Deserialize<string[]>(pendingSetting.Value)
                        ?? throw new JsonException("Pending inspiration review IDs must be a JSON array.");
                }
                catch (JsonException exception)
                {
                    throw new InvalidOperationException(
                        "Cannot delete this project because the pending auto-review ID setting is invalid JSON.",
                        exception);
                }

                var projectItemIds = itemIds.ToHashSet(StringComparer.Ordinal);
                var retainedIds = pendingIds
                    .Where(pendingId => !projectItemIds.Contains(pendingId))
                    .ToArray();
                if (retainedIds.Length != pendingIds.Length)
                {
                    pendingSetting.Value = JsonSerializer.Serialize(retainedIds);
                    pendingSetting.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            var archivedAtUtc = DateTime.UtcNow;
            await db.InspirationReviews
                .Where(review => itemIds.Contains(review.ItemId) &&
                                 (review.State == InspirationReviewState.Queued ||
                                  review.State == InspirationReviewState.Reviewing ||
                                  review.State == InspirationReviewState.PriorityReviewing))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(review => review.State, InspirationReviewState.None)
                    .SetProperty(review => review.LastError, (string?)null),
                    cancellationToken)
                .ConfigureAwait(false);

            await db.InspirationItems
                .Where(item => item.WorkspaceId == workspaceId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.WorkspaceId, InspirationWorkspace.Local)
                    .SetProperty(item => item.ArchivedAtUtc, item => item.ArchivedAtUtc ?? archivedAtUtc)
                    .SetProperty(item => item.UpdatedAtUtc, archivedAtUtc),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        db.InspirationProjects.Remove(project);
        db.InspirationProjectBindings.RemoveRange(await LoadBindingsAsync(db, id, cancellationToken).ConfigureAwait(false));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new InspirationProjectDeletionResult(true, Array.AsReadOnly(itemIds.ToArray()));
    }

    internal static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var normalizedName = name.Trim();
        if (normalizedName.Length > 256)
            throw new ArgumentException("Project name cannot exceed 256 characters.", nameof(name));
        return normalizedName;
    }

    internal static string NormalizeFolderPath(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        var path = folderPath.Trim();
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Project folder must be an absolute path.", nameof(folderPath));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (fullPath.Length > 4096)
            throw new ArgumentException("Project folder path cannot exceed 4096 characters.", nameof(folderPath));
        return fullPath;
    }

    internal static string NormalizeFolderPathKey(string fullPath) => fullPath.ToUpperInvariant();

    internal static void ValidateNewFolder(string fullPath)
    {
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException("The selected project folder does not exist or is unavailable.");
        var probe = ProjectPathPolicy.ResolveForEnumeration(fullPath, string.Empty);
        if (!probe.Allowed)
            throw new ArgumentException(probe.Message ?? "The project folder is not accessible.", nameof(fullPath));
    }

    internal static Task<List<InspirationProjectBindingRow>> LoadBindingsAsync(
        GatewayDbContext db, string projectId, CancellationToken cancellationToken)
        => db.InspirationProjectBindings.Where(binding => binding.ProjectId == projectId)
            .OrderBy(binding => binding.SortOrder).ThenBy(binding => binding.Id)
            .ToListAsync(cancellationToken);

    internal static InspirationProjectBindingRow NewBinding(
        string projectId, string fullPath, int sortOrder, DateTime now)
        => new()
        {
            ProjectId = projectId,
            FolderPath = fullPath,
            NormalizedFolderPath = NormalizeFolderPathKey(fullPath),
            SortOrder = sortOrder,
            BoundAtUtc = now
        };

    internal static void SetPrimaryFolder(InspirationProjectRow row, InspirationProjectBindingRow? primary)
    {
        row.FolderPath = primary?.FolderPath ?? string.Empty;
        row.NormalizedFolderPath = primary?.NormalizedFolderPath ?? $"unbound://{row.Id}";
    }

    internal static async Task EnsureFolderAvailableAsync(
        GatewayDbContext db, string? projectId, string fullPath, string pathKey, CancellationToken cancellationToken)
    {
        if (await db.InspirationProjects.AnyAsync(row => row.Id != projectId && row.NormalizedFolderPath == pathKey, cancellationToken).ConfigureAwait(false) ||
            await db.InspirationProjectBindings.AnyAsync(binding => binding.ProjectId != projectId && binding.NormalizedFolderPath == pathKey, cancellationToken).ConfigureAwait(false))
            throw DuplicateFolderPath(fullPath);
    }

    internal static async Task SaveCatalogAsync(GatewayDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new ProjectCatalogConflictException("The project changed; reload it and try again.", exception);
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            throw new ProjectCatalogConflictException("A folder is already registered to a project.", exception);
        }
    }

    internal static ProjectCatalogConflictException DuplicateFolderPath(string fullPath)
        => new("This folder is already registered as an inspiration project: " + fullPath);

    internal static InspirationProject ToContract(InspirationProjectRow row, IEnumerable<InspirationProjectBindingRow> bindings)
    {
        var folders = bindings.OrderBy(binding => binding.SortOrder).ThenBy(binding => binding.Id, StringComparer.Ordinal)
            .Select(binding => new InspirationProjectFolder(binding.Id, binding.FolderPath)).ToArray();
        return new InspirationProject(row.Id, row.Name, folders.FirstOrDefault()?.FolderPath ?? string.Empty, row.CreatedAtUtc, row.SortOrder)
        {
            CatalogRevision = row.CatalogRevision,
            Folders = Array.AsReadOnly(folders)
        };
    }
}
