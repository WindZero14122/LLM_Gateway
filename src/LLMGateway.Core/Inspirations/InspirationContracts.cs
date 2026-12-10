namespace LLMGateway.Core.Inspirations;

/// <summary>Default single-machine workspace until the Gateway gains named workspaces.</summary>
public static class InspirationWorkspace
{
    public const string Local = "local";

    public static string ForProject(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Length > 120) throw new ArgumentException("Project ID cannot exceed 120 characters.", nameof(id));
        return $"project:{id}";
    }
}

public sealed record InspirationProjectFolder(string Id, string FolderPath);

public sealed record InspirationProject(
    string Id,
    string Name,
    string FolderPath,
    DateTime CreatedAtUtc,
    int SortOrder)
{
    /// <summary>Machine-local bindings, ordered with the primary folder first.</summary>
    public IReadOnlyList<InspirationProjectFolder> Folders { get; init; } = [];
    public long CatalogRevision { get; init; } = 1;
}

public sealed record InspirationProjectDeletionResult(
    bool ProjectDeleted,
    IReadOnlyList<string> ArchivedItemIds);

public interface IInspirationProjectRepository
{
    Task<IReadOnlyList<InspirationProject>> ListAsync(CancellationToken cancellationToken = default);

    Task<InspirationProject> CreateAsync(
        string name,
        string folderPath,
        CancellationToken cancellationToken = default);

    Task<InspirationProject> BindFolderAsync(
        string id,
        string folderPath,
        CancellationToken cancellationToken = default);

    Task<InspirationProjectDeletionResult> DeleteAndArchiveAsync(
        string id,
        CancellationToken cancellationToken = default);
}

public enum InspirationPriority
{
    P0 = 0,
    P1 = 1,
    P2 = 2,
    P3 = 3
}

public enum InspirationReviewState
{
    None = 0,
    Queued = 1,
    Reviewing = 2,
    Reviewed = 3,
    Failed = 4,
    PriorityReviewing = 5,
    PriorityFailed = 6,
    PriorityNeedsConfirmation = 7,
    PrioritySuggestionReady = 8
}

public sealed record InspirationAttachment(
    string Id,
    string FileName,
    string MediaType,
    long Length,
    DateTime CreatedAtUtc,
    string RelativePath);

public sealed record InspirationReview(
    InspirationReviewState State,
    string? Text,
    InspirationPriority? SuggestedPriority,
    string? ModelId,
    DateTime? ReviewedAtUtc,
    string? LastError,
    string? PriorityDecisionMetadataJson = null);

public sealed record InspirationItem(
    string Id,
    string WorkspaceId,
    string? Title,
    string Body,
    InspirationPriority? Priority,
    bool IsReviewing,
    string Source,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? ArchivedAtUtc,
    InspirationReview Review,
    IReadOnlyList<InspirationAttachment> Attachments)
{
    public string ReviewingLabel => IsReviewing ? "在审" : string.Empty;
    public string ArchiveActionText => ArchivedAtUtc is null ? "归档" : "恢复";
    public string AttachmentSummary => $"图片 ({Attachments.Count})";
    public bool IsActive => ArchivedAtUtc is null;
    public string ReviewStatusText => Review.State switch
    {
        InspirationReviewState.None => "尚未评审",
        InspirationReviewState.Queued => "等待评审",
        InspirationReviewState.Reviewing => "正在评审",
        InspirationReviewState.Reviewed => "已完成评审",
        InspirationReviewState.Failed => "评审失败，可重试",
        InspirationReviewState.PriorityReviewing => "正在评审优先级",
        InspirationReviewState.PriorityFailed => "正文已完成，优先级评审失败，可重试",
        InspirationReviewState.PriorityNeedsConfirmation => "正文已完成，优先级建议待确认",
        InspirationReviewState.PrioritySuggestionReady => "已完成正文和优先级建议",
        _ => "评审状态未知"
    };
    public string ReviewResultText => Review.State switch
    {
        InspirationReviewState.Reviewed => Review.Text ?? string.Empty,
        InspirationReviewState.Failed => Review.LastError ?? string.Empty,
        InspirationReviewState.PriorityFailed => Review.Text ?? string.Empty,
        InspirationReviewState.PriorityNeedsConfirmation => Review.Text ?? string.Empty,
        InspirationReviewState.PrioritySuggestionReady => Review.Text ?? string.Empty,
        _ => string.Empty
    };

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title)) return Title.Trim();
            var firstLine = Body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim())
                .FirstOrDefault(static line => line.Length > 0);
            return string.IsNullOrWhiteSpace(firstLine)
                ? "未命名灵感"
                : firstLine.Length <= 72 ? firstLine : firstLine[..72] + "…";
        }
    }
}

public interface IInspirationRepository
{
    Task<int> PurgeExpiredArchivedAsync(DateTime utcNow, CancellationToken cancellationToken = default);

    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<InspirationItem>> ListAsync(
        string workspaceId,
        bool includeArchived = false,
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> GetAsync(
        string workspaceId,
        string id,
        CancellationToken cancellationToken = default);

    Task<InspirationItem> CreateAsync(
        string workspaceId,
        string? title,
        string body,
        InspirationPriority? priority = null,
        string source = "user",
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> UpdateAsync(
        string workspaceId,
        string id,
        string? title,
        string body,
        InspirationPriority? priority,
        bool isReviewing,
        CancellationToken cancellationToken = default);

    Task<int> SetReviewingBatchAsync(
        string workspaceId,
        IEnumerable<string> ids,
        bool isReviewing,
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> SetPriorityForUnmodifiedItemAsync(
        string workspaceId,
        string id,
        DateTime expectedUpdatedAtUtc,
        InspirationPriority priority,
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> SetReviewAsync(
        string workspaceId,
        string id,
        InspirationReview review,
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> SetReviewForUnmodifiedItemAsync(
        string workspaceId,
        string id,
        DateTime expectedUpdatedAtUtc,
        InspirationReview review,
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> CompleteReviewAsync(
        string workspaceId,
        string id,
        DateTime expectedUpdatedAtUtc,
        InspirationReview review,
        InspirationPriority? priority,
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> ArchiveAsync(
        string workspaceId,
        string id,
        CancellationToken cancellationToken = default);

    Task<InspirationItem?> RestoreAsync(
        string workspaceId,
        string id,
        CancellationToken cancellationToken = default);

    Task<InspirationAttachment?> AddAttachmentAsync(
        string workspaceId,
        string id,
        string fileName,
        string relativePath,
        string mediaType,
        long length,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveAttachmentAsync(
        string workspaceId,
        string id,
        string attachmentId,
        CancellationToken cancellationToken = default);
}

public static class InspirationArchivePolicy
{
    public static TimeSpan RetentionPeriod { get; } = TimeSpan.FromDays(7);

    public static DateTime GetExpiryCutoffUtc(DateTime utcNow)
    {
        if (utcNow.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Archive cleanup time must be UTC.", nameof(utcNow));
        return utcNow - RetentionPeriod;
    }
}
