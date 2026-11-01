using LLMGateway.Core.Inspirations;
using LLMGateway.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>SQLite store for the local, workspace-scoped inspiration library.</summary>
public sealed class SqliteInspirationRepository : IInspirationRepository
{
    public const int MaximumBodyLength = 20_000;
    public const int MaximumReviewLength = 12_000;
    public const int MaximumAttachmentsPerItem = 4;
    public const long MaximumAttachmentBytes = 8 * 1024 * 1024;
    public const long MaximumTotalAttachmentBytes = 20 * 1024 * 1024;

    private static readonly HashSet<string> AllowedImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif"
    };

    private readonly IDataDirectoryProvider _directories;
    private readonly DbContextOptions<GatewayDbContext> _options;
    private readonly SqliteGatewayConfigurationRepository _databaseInitializer;

    public SqliteInspirationRepository(IDataDirectoryProvider directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _directories = directories;
        _databaseInitializer = new SqliteGatewayConfigurationRepository(directories);
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
            .Options;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
        => _databaseInitializer.InitializeAsync(cancellationToken);

    public async Task<int> PurgeExpiredArchivedAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var cutoffUtc = InspirationArchivePolicy.GetExpiryCutoffUtc(utcNow);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var expiredItems = db.InspirationItems.Where(item =>
            item.ArchivedAtUtc.HasValue && item.ArchivedAtUtc.Value < cutoffUtc);
        var attachmentPaths = await db.InspirationAttachments.AsNoTracking()
            .Where(attachment => db.InspirationItems.Any(item =>
                item.Id == attachment.ItemId && item.ArchivedAtUtc.HasValue && item.ArchivedAtUtc.Value < cutoffUtc))
            .Select(attachment => attachment.RelativePath)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var deletedCount = await expiredItems.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (deletedCount == 0) return 0;

        foreach (var relativePath in attachmentPaths)
        {
            try
            {
                var path = _directories.GetFilePath(relativePath);
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Database rows are already purged; an orphan image must not block future cleanup.
            }
        }

        return deletedCount;
    }

    public async Task<IReadOnlyList<InspirationItem>> ListAsync(
        string workspaceId,
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        await using var db = new GatewayDbContext(_options);
        var query = db.InspirationItems.AsNoTracking().Where(row => row.WorkspaceId == workspaceId);
        if (!includeArchived) query = query.Where(row => row.ArchivedAtUtc == null);
        var rows = await query
            .OrderByDescending(row => row.IsReviewing)
            .ThenBy(row => row.Priority.HasValue ? (int)row.Priority.Value : 99)
            .ThenByDescending(row => row.UpdatedAtUtc)
            .ThenByDescending(row => row.CreatedAtUtc)
            .ThenBy(row => row.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return await MaterializeAsync(db, rows, cancellationToken).ConfigureAwait(false);
    }

    public async Task<InspirationItem?> GetAsync(
        string workspaceId,
        string id,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.InspirationItems.AsNoTracking()
            .SingleOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return null;
        var items = await MaterializeAsync(db, [row], cancellationToken).ConfigureAwait(false);
        return items[0];
    }

    public async Task<InspirationItem> CreateAsync(
        string workspaceId,
        string? title,
        string body,
        InspirationPriority? priority = null,
        string source = "user",
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        ValidateText(title, body, priority);
        if (source is not ("user" or "agent"))
            throw new ArgumentOutOfRangeException(nameof(source), "Source must be 'user' or 'agent'.");

        var now = DateTime.UtcNow;
        var row = new InspirationItemRow
        {
            Id = Guid.NewGuid().ToString("N"),
            WorkspaceId = workspaceId,
            Title = NormalizeTitle(title),
            Body = body.Trim(),
            Priority = priority,
            Source = source,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        const string projectWorkspacePrefix = "project:";
        if (workspaceId.StartsWith(projectWorkspacePrefix, StringComparison.Ordinal))
        {
            var projectId = workspaceId[projectWorkspacePrefix.Length..];
            if (!await db.InspirationProjects.AnyAsync(
                    project => project.Id == projectId,
                    cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Inspiration project no longer exists; the idea was not saved.");
        }
        db.InspirationItems.Add(row);
        db.InspirationReviews.Add(new InspirationReviewRow
        {
            ItemId = row.Id,
            State = InspirationReviewState.None,
            Text = string.Empty
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (await GetAsync(workspaceId, row.Id, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<InspirationItem?> UpdateAsync(
        string workspaceId,
        string id,
        string? title,
        string body,
        InspirationPriority? priority,
        bool isReviewing,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        ValidateText(title, body, priority);
        await using var db = new GatewayDbContext(_options);
        var row = await db.InspirationItems.SingleOrDefaultAsync(
            item => item.WorkspaceId == workspaceId && item.Id == id && item.ArchivedAtUtc == null,
            cancellationToken).ConfigureAwait(false);
        if (row is null) return null;
        row.Title = NormalizeTitle(title);
        row.Body = body.Trim();
        row.Priority = priority;
        row.IsReviewing = isReviewing;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await GetAsync(workspaceId, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> SetReviewingBatchAsync(
        string workspaceId,
        IEnumerable<string> ids,
        bool isReviewing,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        ArgumentNullException.ThrowIfNull(ids);
        var targetIds = ids
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (targetIds.Length == 0) return 0;

        await using var db = new GatewayDbContext(_options);
        var updatedAtUtc = DateTime.UtcNow;
        return await db.InspirationItems
            .Where(item => item.WorkspaceId == workspaceId &&
                           item.ArchivedAtUtc == null &&
                           item.IsReviewing != isReviewing &&
                           targetIds.Contains(item.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.IsReviewing, isReviewing)
                .SetProperty(item => item.UpdatedAtUtc, updatedAtUtc), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<InspirationItem?> SetPriorityForUnmodifiedItemAsync(
        string workspaceId,
        string id,
        DateTime expectedUpdatedAtUtc,
        InspirationPriority priority,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        if (!Enum.IsDefined(priority))
            throw new ArgumentOutOfRangeException(nameof(priority));

        await using var db = new GatewayDbContext(_options);
        var updatedAtUtc = DateTime.UtcNow;
        if (updatedAtUtc <= expectedUpdatedAtUtc)
            updatedAtUtc = expectedUpdatedAtUtc.AddTicks(1);
        var updated = await db.InspirationItems
            .Where(item => item.WorkspaceId == workspaceId && item.Id == id &&
                           item.ArchivedAtUtc == null && item.UpdatedAtUtc == expectedUpdatedAtUtc)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Priority, priority)
                .SetProperty(item => item.UpdatedAtUtc, updatedAtUtc), cancellationToken)
            .ConfigureAwait(false);
        return updated == 0
            ? null
            : await GetAsync(workspaceId, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<InspirationItem?> SetReviewAsync(
        string workspaceId,
        string id,
        InspirationReview review,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        ValidateReview(review);

        await using var db = new GatewayDbContext(_options);
        var exists = await db.InspirationItems.AnyAsync(
            item => item.WorkspaceId == workspaceId && item.Id == id && item.ArchivedAtUtc == null,
            cancellationToken).ConfigureAwait(false);
        if (!exists) return null;
        var row = await db.InspirationReviews.SingleAsync(item => item.ItemId == id, cancellationToken).ConfigureAwait(false);
        row.State = review.State;
        row.Text = review.Text ?? string.Empty;
        row.SuggestedPriority = review.SuggestedPriority;
        row.ModelId = review.ModelId;
        row.ReviewedAtUtc = review.ReviewedAtUtc;
        row.LastError = review.LastError;
        row.PriorityDecisionMetadataJson = review.PriorityDecisionMetadataJson;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await GetAsync(workspaceId, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<InspirationItem?> SetReviewForUnmodifiedItemAsync(
        string workspaceId,
        string id,
        DateTime expectedUpdatedAtUtc,
        InspirationReview review,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        ValidateReview(review);

        await using var db = new GatewayDbContext(_options);
        var updated = await db.InspirationReviews
            .Where(row => row.ItemId == id && db.InspirationItems.Any(item =>
                item.WorkspaceId == workspaceId && item.Id == id && item.ArchivedAtUtc == null &&
                item.UpdatedAtUtc == expectedUpdatedAtUtc))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.State, review.State)
                .SetProperty(row => row.Text, review.Text ?? string.Empty)
                .SetProperty(row => row.SuggestedPriority, review.SuggestedPriority)
                .SetProperty(row => row.ModelId, review.ModelId)
                .SetProperty(row => row.ReviewedAtUtc, review.ReviewedAtUtc)
                .SetProperty(row => row.LastError, review.LastError)
                .SetProperty(row => row.PriorityDecisionMetadataJson, review.PriorityDecisionMetadataJson),
                cancellationToken).ConfigureAwait(false);
        return updated == 0
            ? null
            : await GetAsync(workspaceId, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<InspirationItem?> CompleteReviewAsync(
        string workspaceId,
        string id,
        DateTime expectedUpdatedAtUtc,
        InspirationReview review,
        InspirationPriority? priority,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        ValidateReview(review);
        if (priority is { } value && !Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(priority));

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var completedAtUtc = DateTime.UtcNow;
        if (completedAtUtc <= expectedUpdatedAtUtc)
            completedAtUtc = expectedUpdatedAtUtc.AddTicks(1);

        var items = db.InspirationItems.Where(item =>
            item.WorkspaceId == workspaceId && item.Id == id &&
            item.ArchivedAtUtc == null && item.UpdatedAtUtc == expectedUpdatedAtUtc);
        var updated = priority is { } reviewedPriority
            ? await items.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Priority, reviewedPriority)
                .SetProperty(item => item.UpdatedAtUtc, completedAtUtc), cancellationToken).ConfigureAwait(false)
            : await items.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.UpdatedAtUtc, completedAtUtc), cancellationToken).ConfigureAwait(false);
        if (updated == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var row = await db.InspirationReviews.SingleAsync(item => item.ItemId == id, cancellationToken).ConfigureAwait(false);
        ApplyReview(row, review);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await GetAsync(workspaceId, id, cancellationToken).ConfigureAwait(false);
    }

    public Task<InspirationItem?> ArchiveAsync(
        string workspaceId,
        string id,
        CancellationToken cancellationToken = default)
        => ChangeArchiveStateAsync(workspaceId, id, archived: true, cancellationToken);

    public Task<InspirationItem?> RestoreAsync(
        string workspaceId,
        string id,
        CancellationToken cancellationToken = default)
        => ChangeArchiveStateAsync(workspaceId, id, archived: false, cancellationToken);

    public async Task<InspirationAttachment?> AddAttachmentAsync(
        string workspaceId,
        string id,
        string fileName,
        string relativePath,
        string mediaType,
        long length,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (fileName.Length > 255 || Path.GetFileName(fileName) != fileName)
            throw new ArgumentException("Attachment name must be a simple file name no longer than 255 characters.", nameof(fileName));
        if (!AllowedImageTypes.Contains(mediaType))
            throw new ArgumentException("Only PNG, JPEG, WebP, or GIF images are supported.", nameof(mediaType));
        if (length is <= 0 or > MaximumAttachmentBytes)
            throw new ArgumentOutOfRangeException(nameof(length), $"Images must be between 1 byte and {MaximumAttachmentBytes} bytes.");

        await using var db = new GatewayDbContext(_options);
        var item = await db.InspirationItems.SingleOrDefaultAsync(
            row => row.WorkspaceId == workspaceId && row.Id == id && row.ArchivedAtUtc == null,
            cancellationToken).ConfigureAwait(false);
        if (item is null) return null;
        var attachments = await db.InspirationAttachments.Where(row => row.ItemId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (attachments.Count >= MaximumAttachmentsPerItem)
            throw new InvalidOperationException($"An inspiration can contain at most {MaximumAttachmentsPerItem} images.");
        if (attachments.Sum(static row => row.Length) + length > MaximumTotalAttachmentBytes)
            throw new InvalidOperationException($"Total image size cannot exceed {MaximumTotalAttachmentBytes} bytes per inspiration.");

        var requiredPrefix = $"inspirations/{id}/";
        if (!relativePath.StartsWith(requiredPrefix, StringComparison.Ordinal) ||
            relativePath.Contains("..", StringComparison.Ordinal) ||
            relativePath.Contains('\\'))
            throw new ArgumentException("Attachment path is outside its inspiration folder.", nameof(relativePath));
        _ = _directories.GetFilePath(relativePath); // Also applies the data-root traversal check.
        var rowAttachment = new InspirationAttachmentRow
        {
            Id = Guid.NewGuid().ToString("N"),
            ItemId = id,
            RelativePath = relativePath,
            FileName = fileName,
            MediaType = mediaType,
            Length = length,
            CreatedAtUtc = DateTime.UtcNow
        };
        db.InspirationAttachments.Add(rowAttachment);
        item.UpdatedAtUtc = NextUpdateTimestamp(item.UpdatedAtUtc);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToAttachment(rowAttachment);
    }

    public async Task<bool> RemoveAttachmentAsync(
        string workspaceId,
        string id,
        string attachmentId,
        CancellationToken cancellationToken = default)
    {
        ValidateWorkspace(workspaceId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.InspirationAttachments.SingleOrDefaultAsync(
            attachment => attachment.Id == attachmentId && attachment.ItemId == id &&
                          db.InspirationItems.Any(item => item.Id == id && item.WorkspaceId == workspaceId),
            cancellationToken).ConfigureAwait(false);
        if (row is null) return false;
        db.InspirationAttachments.Remove(row);
        var item = await db.InspirationItems.SingleOrDefaultAsync(
            candidate => candidate.Id == id && candidate.WorkspaceId == workspaceId,
            cancellationToken).ConfigureAwait(false);
        if (item is not null) item.UpdatedAtUtc = NextUpdateTimestamp(item.UpdatedAtUtc);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = _directories.GetFilePath(row.RelativePath);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // The row is removed; a stale orphan image must not block editing.
        }
        return true;
    }

    private async Task<InspirationItem?> ChangeArchiveStateAsync(
        string workspaceId,
        string id,
        bool archived,
        CancellationToken cancellationToken)
    {
        ValidateWorkspace(workspaceId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.InspirationItems.SingleOrDefaultAsync(
            item => item.WorkspaceId == workspaceId && item.Id == id,
            cancellationToken).ConfigureAwait(false);
        if (row is null) return null;
        row.ArchivedAtUtc = archived ? DateTime.UtcNow : null;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await GetAsync(workspaceId, id, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<InspirationItem>> MaterializeAsync(
        GatewayDbContext db,
        IReadOnlyList<InspirationItemRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return [];
        var ids = rows.Select(static row => row.Id).ToArray();
        var reviews = await db.InspirationReviews.AsNoTracking().Where(row => ids.Contains(row.ItemId))
            .ToDictionaryAsync(row => row.ItemId, cancellationToken).ConfigureAwait(false);
        var attachments = await db.InspirationAttachments.AsNoTracking().Where(row => ids.Contains(row.ItemId))
            .OrderBy(row => row.CreatedAtUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        var attachmentsByItem = attachments.GroupBy(static row => row.ItemId)
            .ToDictionary(static group => group.Key, static group => (IReadOnlyList<InspirationAttachment>)group.Select(ToAttachment).ToArray());
        return rows.Select(row => new InspirationItem(
            row.Id,
            row.WorkspaceId,
            row.Title,
            row.Body,
            row.Priority,
            row.IsReviewing,
            row.Source,
            row.CreatedAtUtc,
            row.UpdatedAtUtc,
            row.ArchivedAtUtc,
            reviews.TryGetValue(row.Id, out var review) ? ToReview(review) : new InspirationReview(InspirationReviewState.None, null, null, null, null, null),
            attachmentsByItem.TryGetValue(row.Id, out var itemAttachments) ? itemAttachments : []))
            .ToArray();
    }

    private static InspirationReview ToReview(InspirationReviewRow row)
        => new(row.State, row.Text, row.SuggestedPriority, row.ModelId, row.ReviewedAtUtc, row.LastError,
            row.PriorityDecisionMetadataJson);

    private static void ValidateReview(InspirationReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!Enum.IsDefined(review.State) || (review.SuggestedPriority is { } p && !Enum.IsDefined(p)))
            throw new ArgumentOutOfRangeException(nameof(review));
        if (review.Text?.Length > MaximumReviewLength)
            throw new ArgumentException($"Review text cannot exceed {MaximumReviewLength} characters.", nameof(review));
        if (review.ModelId?.Length > 256 || review.LastError?.Length > 1024 || review.PriorityDecisionMetadataJson?.Length > 4096)
            throw new ArgumentException("Review metadata exceeds the supported length.", nameof(review));
    }

    private static void ApplyReview(InspirationReviewRow row, InspirationReview review)
    {
        row.State = review.State;
        row.Text = review.Text ?? string.Empty;
        row.SuggestedPriority = review.SuggestedPriority;
        row.ModelId = review.ModelId;
        row.ReviewedAtUtc = review.ReviewedAtUtc;
        row.LastError = review.LastError;
        row.PriorityDecisionMetadataJson = review.PriorityDecisionMetadataJson;
    }

    private static InspirationAttachment ToAttachment(InspirationAttachmentRow row)
        => new(row.Id, row.FileName, row.MediaType, row.Length, row.CreatedAtUtc, row.RelativePath);

    private static void ValidateWorkspace(string workspaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        if (workspaceId.Length > 128) throw new ArgumentException("Workspace ID cannot exceed 128 characters.", nameof(workspaceId));
    }

    private static void ValidateText(string? title, string body, InspirationPriority? priority)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (title?.Length > 512) throw new ArgumentException("Title cannot exceed 512 characters.", nameof(title));
        if (string.IsNullOrWhiteSpace(body)) throw new ArgumentException("Inspiration body cannot be empty.", nameof(body));
        if (body.Length > MaximumBodyLength) throw new ArgumentException($"Body cannot exceed {MaximumBodyLength} characters.", nameof(body));
        if (priority is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(priority));
    }

    private static string? NormalizeTitle(string? title)
        => string.IsNullOrWhiteSpace(title) ? null : title.Trim();

    private static DateTime NextUpdateTimestamp(DateTime current)
    {
        var now = DateTime.UtcNow;
        return now > current ? now : current.AddTicks(1);
    }
}
