using System.Text.Json;
using LLMGateway.Core.Inspirations;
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
        var rows = await db.InspirationProjects.AsNoTracking()
            .OrderBy(row => row.SortOrder)
            .ThenBy(row => row.Name)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var bindings = await db.InspirationProjectBindings.AsNoTracking()
            .ToDictionaryAsync(binding => binding.ProjectId, binding => binding.FolderPath, StringComparer.OrdinalIgnoreCase, cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(row => bindings.TryGetValue(row.Id, out var path)
            ? new InspirationProject(row.Id, row.Name, path, row.CreatedAtUtc, row.SortOrder)
            : ToContract(row)).ToArray();
    }

    public async Task<InspirationProject> CreateAsync(
        string name,
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        var normalizedName = name.Trim();
        if (normalizedName.Length > 256)
            throw new ArgumentException("Project name cannot exceed 256 characters.", nameof(name));

        var fullPath = NormalizeFolderPath(folderPath);
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException($"Project folder does not exist: {fullPath}");
        var pathKey = NormalizeFolderPathKey(fullPath);

        await using var db = new GatewayDbContext(_options);
        if (await db.InspirationProjects.AnyAsync(row => row.NormalizedFolderPath == pathKey, cancellationToken).ConfigureAwait(false) ||
            await db.InspirationProjectBindings.AnyAsync(binding => binding.NormalizedFolderPath == pathKey, cancellationToken).ConfigureAwait(false))
            throw DuplicateFolderPath(fullPath);

        var maxSortOrder = await db.InspirationProjects.Select(row => (int?)row.SortOrder)
            .MaxAsync(cancellationToken).ConfigureAwait(false) ?? -1;
        var row = new InspirationProjectRow
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = normalizedName,
            FolderPath = fullPath,
            NormalizedFolderPath = pathKey,
            CreatedAtUtc = DateTime.UtcNow,
            SortOrder = checked(maxSortOrder + 1)
        };
        db.InspirationProjects.Add(row);
        db.InspirationProjectBindings.Add(new InspirationProjectBindingRow
        {
            ProjectId = row.Id,
            FolderPath = fullPath,
            NormalizedFolderPath = pathKey,
            BoundAtUtc = DateTime.UtcNow
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (IsUniqueConstraintViolation(exception))
        {
            throw DuplicateFolderPath(fullPath, exception);
        }
        return ToContract(row);
    }

    public async Task<InspirationProject> BindFolderAsync(
        string id,
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        var fullPath = NormalizeFolderPath(folderPath);
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException($"Project folder does not exist: {fullPath}");
        var pathKey = NormalizeFolderPathKey(fullPath);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.InspirationProjects.SingleOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("同步导入的项目不存在。");
        if (await db.InspirationProjects.AnyAsync(p => p.Id != id && p.NormalizedFolderPath == pathKey, cancellationToken).ConfigureAwait(false) ||
            await db.InspirationProjectBindings.AnyAsync(p => p.ProjectId != id && p.NormalizedFolderPath == pathKey, cancellationToken).ConfigureAwait(false))
        {
            throw DuplicateFolderPath(fullPath);
        }

        var binding = await db.InspirationProjectBindings.FindAsync([id], cancellationToken).ConfigureAwait(false)
            ?? new InspirationProjectBindingRow { ProjectId = id };
        binding.FolderPath = fullPath;
        binding.NormalizedFolderPath = pathKey;
        binding.BoundAtUtc = DateTime.UtcNow;
        if (db.Entry(binding).State == EntityState.Detached) db.InspirationProjectBindings.Add(binding);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (IsUniqueConstraintViolation(exception))
        {
            throw DuplicateFolderPath(fullPath, exception);
        }
        return new InspirationProject(row.Id, row.Name, fullPath, row.CreatedAtUtc, row.SortOrder);
    }

    public async Task<InspirationProjectDeletionResult> DeleteAndArchiveAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var project = await db.InspirationProjects.SingleOrDefaultAsync(
            row => row.Id == id,
            cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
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
        var binding = await db.InspirationProjectBindings.FindAsync([id], cancellationToken).ConfigureAwait(false);
        if (binding is not null) db.InspirationProjectBindings.Remove(binding);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new InspirationProjectDeletionResult(true, Array.AsReadOnly(itemIds.ToArray()));
    }

    private static string NormalizeFolderPath(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath.Trim());
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    private static string NormalizeFolderPathKey(string fullPath)
        => fullPath.ToUpperInvariant();

    private static bool IsUniqueConstraintViolation(DbUpdateException exception)
        => exception.InnerException is SqliteException
        {
            SqliteExtendedErrorCode: 2067
        };

    private static InvalidOperationException DuplicateFolderPath(string fullPath, Exception? innerException = null)
        => new($"This folder is already registered as an inspiration project: {fullPath}", innerException);

    private static InspirationProject ToContract(InspirationProjectRow row)
        => new(row.Id, row.Name, row.FolderPath, row.CreatedAtUtc, row.SortOrder);
}
