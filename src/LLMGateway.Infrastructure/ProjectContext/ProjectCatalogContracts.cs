namespace LLMGateway.Infrastructure.ProjectContext;

public sealed record ProjectFolderEdit(string? Id, string FolderPath);

public sealed class ProjectCatalogConflictException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public enum ProjectCatalogSyncChange
{
    Imported,
    WorkspaceRegistered,
    WorkspaceReactivated,
    WorkspaceDeactivated,
    WorkspaceExists,
    Unchanged
}

public sealed record ProjectCatalogSyncResult(
    IReadOnlyList<ProjectCatalogSyncChange> Changes,
    IReadOnlyList<string>? Warnings = null,
    IReadOnlyList<string>? ActiveWorkspaceIds = null,
    IReadOnlyList<string>? SyncedProjectIds = null);

public sealed record ProjectCatalogCreateResult(
    string InspirationProjectId,
    string ContextProjectId,
    string WorkspaceId,
    string WorkstreamId);
