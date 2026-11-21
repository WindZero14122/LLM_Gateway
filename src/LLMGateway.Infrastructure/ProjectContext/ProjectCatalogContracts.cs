namespace LLMGateway.Infrastructure.ProjectContext;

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
