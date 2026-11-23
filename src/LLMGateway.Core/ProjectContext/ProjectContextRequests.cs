using System.Text.Json.Serialization;

namespace LLMGateway.Core.ProjectContext;

public static class ProjectContextErrorCodes
{
    public const string WorkspaceNotRegistered = "workspace_not_registered";
    public const string WorkstreamSelectionRequired = "workstream_selection_required";
    public const string ScopeMismatch = "scope_mismatch";
    public const string RevisionConflict = "revision_conflict";
    public const string IdempotencyConflict = "idempotency_conflict";
    public const string DocumentChanged = "document_changed";
    public const string DocumentUnavailable = "document_unavailable";
    public const string DocumentTooLarge = "document_too_large";
    public const string CursorInvalid = "cursor_invalid";
    public const string AccessDenied = "access_denied";
    public const string InvalidArgument = "invalid_argument";
    public const string SessionNotFound = "session_not_found";
    public const string EmbeddingModelUnavailable = "embedding_model_unavailable";
    public const string EmbeddingFailed = "embedding_failed";
    public const string MemoryNotFound = "memory_not_found";
}

public sealed record ProjectContextError(
    string Code,
    string Message,
    object? Details = null);

public sealed record ProjectContextOpenRequest(
    string? WorkspaceId,
    string? WorkstreamId,
    string? Task,
    string? Phase,
    IReadOnlyList<string>? ModuleTags,
    IReadOnlyList<string>? TargetPaths,
    string? ClientSessionKey,
    string? HarnessName,
    string? WorkspacePath = null);

public sealed record RequiredDocumentItem(
    string DocumentId,
    string Title,
    DocumentSourceKind SourceKind,
    string? RelativePath,
    DocumentReadMode ReadMode,
    int Revision,
    string ContentSha256,
    string? MatchReason);

public sealed record WorkstreamCandidate(
    string Id,
    string Title,
    string Objective,
    string Phase,
    string? TargetBranch,
    int Revision);

public sealed record ProjectCoreStandard(string MemoryId, string Summary, bool Truncated);

public sealed record ProjectContextFocus(
    string? WorkstreamId,
    string? Title,
    string? Objective,
    string? Phase,
    string? CheckpointId,
    string? CheckpointSummary,
    DateTime? CheckpointAtUtc);

public sealed record ProjectContextBootstrap(
    IReadOnlyList<ProjectCoreStandard> CoreStandards,
    ProjectContextFocus Focus,
    IReadOnlyList<string> Workflow);

public sealed record ProjectContextOpenResponse(
    int SchemaVersion,
    string SessionId,
    string ProjectId,
    string ProjectName,
    int ProjectRevision,
    string WorkspaceId,
    string? WorkstreamId,
    string? WorkstreamTitle,
    int? WorkstreamRevision,
    string? ConfirmedPlan,
    IReadOnlyList<RequiredDocumentItem> RequiredDocuments,
    CheckpointPayload? LatestCheckpoint,
    GitObservedState GitState,
    long EventCursor,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<WorkstreamCandidate>? AvailableWorkstreams = null,
    bool Ready = true,
    ProjectContextBootstrap? Bootstrap = null);

public sealed record ProjectDocumentReadRequest(
    string SessionId,
    string DocumentId,
    string? PageToken);

public sealed record ProjectDocumentReadResponse(
    int SchemaVersion,
    string DocumentId,
    string Title,
    DocumentSourceKind SourceKind,
    string? RelativePath,
    int Revision,
    string ContentSha256,
    int PageIndex,
    int TotalBytes,
    string Content,
    bool IsComplete,
    string? NextPageToken);

public sealed record ProjectContextChangesRequest(
    string SessionId,
    long AfterCursor,
    int Limit = 50);

public sealed record DocumentChangedItem(
    string DocumentId,
    string Title,
    int OldRevision,
    int NewRevision,
    string NewContentSha256);

public sealed record ProjectContextChangesResponse(
    int SchemaVersion,
    long NextCursor,
    bool HasMore,
    IReadOnlyList<ContextEvent> Events,
    IReadOnlyList<DocumentChangedItem> ChangedDocuments,
    int CurrentProjectRevision,
    int? CurrentWorkstreamRevision);

public sealed record ProjectCheckpointAppendRequest(
    string SessionId,
    string IdempotencyKey,
    CheckpointPayload Payload);

public sealed record ProjectCheckpointAppendResponse(
    int SchemaVersion,
    string CheckpointId,
    DateTime CreatedAtUtc,
    long EventCursor);

public sealed record ProjectChangeProposeRequest(
    string SessionId,
    string IdempotencyKey,
    ProposalTargetKind TargetKind,
    string? TargetId,
    int ExpectedRevision,
    string ProposedPayloadJson,
    string Justification);

public sealed record ProjectChangeProposeResponse(
    int SchemaVersion,
    string ProposalId,
    ProposalStatus Status,
    int CurrentRevision,
    DateTime CreatedAtUtc);
