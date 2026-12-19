using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Core.ProjectContext;


public static class ProjectContextScopes
{
    public const string CheckpointAppend = "checkpoint.append";
    public const string ProposalCreate = "proposal.create";
    public const string DocumentRead = "document.read";
    public const string ContextRead = "context.read";

    public const string MemoryStore = "memory.store";
    public const string MemoryRead = "memory.read";

    public static readonly string[] DefaultScopes = [CheckpointAppend, ProposalCreate, DocumentRead, ContextRead, MemoryStore, MemoryRead];
}
public static class ProjectContextConstants
{
    public const int CurrentSchemaVersion = 1;
    public const string UnboundCredentialPrefix = "sk-pmem-";
    public const string ProjectCredentialPrefix = "sk-project-";
    public const int MaxDocumentPageBytes = 16 * 1024; // 16 KiB
    public const int MaxDocumentTotalBytes = 1024 * 1024; // 1 MiB
    public const int MaxOpenContextBudgetBytes = 32 * 1024; // 32 KiB
    public const int MaxMemoryContentBytes = 16 * 1024;
    public const int MaxMemoryEmbeddingDimensions = 8192;
    public const int MaxMemoryTags = 32;
    public const int MaxMemoryTagLength = 64;
    public const int MaxMemorySearchLimit = 20;
    public const int MaxMemorySearchCandidates = 2000;
    public const string CoreStandardTag = "development-standard";
    public const int MaxBootstrapStandards = 6;
    public const int MaxBootstrapStandardChars = 384;
}

public enum DocumentSourceKind
{
    RepositoryFile = 1,
    GatewayText = 2
}

public enum DocumentReadMode
{
    Always = 1,
    Conditional = 2,
    Reference = 3
}

public enum ProjectContextWorkstreamStatus
{
    Active = 1,
    Paused = 2,
    Completed = 3,
    Archived = 4
}

public enum EvidenceKind
{
    Test = 1,
    Build = 2,
    Package = 3,
    Deployment = 4,
    Upstream = 5
}

public enum EvidenceStatus
{
    Passed = 1,
    Failed = 2,
    NotRun = 3
}

public enum EvidenceOrigin
{
    AgentReported = 1,
    GatewayObserved = 2
}

public sealed record ContextProject(
    string Id,
    string Name,
    int Revision,
    string? DefaultWorkstreamId,
    bool IsArchived,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record ContextWorkspace(
    string Id,
    string ProjectId,
    string MachineId,
    string RootPath,
    string NormalizedRootPath,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record ContextWorkstream(
    string Id,
    string ProjectId,
    string Title,
    string Objective,
    string Phase,
    IReadOnlyList<string> Scope,
    IReadOnlyList<string> AcceptanceCriteria,
    string? TargetBranch,
    string? ConfirmedPlan,
    string? WorkspaceId,
    int Revision,
    ProjectContextWorkstreamStatus Status,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record ContextSession(
    string Id,
    string ProjectId,
    string WorkspaceId,
    string? WorkstreamId,
    string CredentialId,
    string ClientSessionKey,
    string HarnessName,
    int SchemaVersion,
    DateTime CreatedAtUtc,
    DateTime LastActiveAtUtc);

public sealed record ContextDocument(
    string Id,
    string ProjectId,
    string Title,
    DocumentSourceKind SourceKind,
    string? RelativePath,
    string? TextRevisionId,
    DocumentReadMode ReadMode,
    IReadOnlyList<string> ApplicablePhases,
    IReadOnlyList<string> ApplicableModuleTags,
    IReadOnlyList<string> ApplicablePathPrefixes,
    int Revision,
    bool IsArchived,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record CheckpointEvidence(
    EvidenceKind Kind,
    EvidenceStatus Status,
    string? WorkspaceId,
    string? CommitSha,
    string? CommandSummary,
    string? ArtifactReference,
    EvidenceOrigin Origin);

public sealed record GitObservedState(
    bool IsGitRepository,
    string? Branch,
    string? HeadCommitSha,
    bool HasUncommittedChanges);

public sealed record CheckpointPayload(
    string Summary,
    IReadOnlyList<string> Completed,
    IReadOnlyList<string> Remaining,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> NextSteps,
    IReadOnlyList<string> ChangedPaths,
    IReadOnlyList<CheckpointEvidence> Evidence,
    GitObservedState? ReportedGitState);

public sealed record ContextCheckpoint(
    string Id,
    string ProjectId,
    string? WorkstreamId,
    string SessionId,
    string IdempotencyKey,
    CheckpointPayload Payload,
    string? SupersedesId,
    DateTime CreatedAtUtc);

public enum ProposalTargetKind
{
    Document = 1,
    Workstream = 2,
    Project = 3
}

public enum ProposalStatus
{
    Pending = 1,
    Accepted = 2,
    Rejected = 3
}

public sealed record ContextProposal(
    string Id,
    string ProjectId,
    string? WorkstreamId,
    string SessionId,
    string IdempotencyKey,
    ProposalTargetKind TargetKind,
    string? TargetId,
    int ExpectedRevision,
    string ProposedPayloadJson,
    string Justification,
    ProposalStatus Status,
    DateTime CreatedAtUtc,
    DateTime? ProcessedAtUtc);

public sealed record ContextCredential(
    string Id,
    string ProjectId,
    string Name,
    string KeyHash,
    IReadOnlyList<string> Scopes,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime? ExpiresAtUtc);

public sealed record UnboundMcpCredential(string Id, string Name, string KeyHash,
    IReadOnlyList<string> Scopes, DateTime CreatedAtUtc, DateTime? ExpiresAtUtc);

public sealed record ContextEvent(
    long Cursor,
    string ProjectId,
    string? WorkstreamId,
    string EventType,
    string EntityId,
    int? EntityRevision,
    string PayloadJson,
    DateTime CreatedAtUtc);


public sealed record ContextMemoryItem(
    string Id,
    string ProjectId,
    string? WorkspaceId,
    string? WorkstreamId,
    string Content,
    string? EmbeddingModelKey,
    int EmbeddingDimensions,
    IReadOnlyList<string> Tags,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public sealed record ContextMemoryListResponse(
    int SchemaVersion,
    IReadOnlyList<ContextMemoryItem> Memories);

public sealed record ContextMemorySearchResult(
    string MemoryId,
    string Content,
    float Score,
    string MatchType,
    IReadOnlyList<string> Tags,
    DateTime CreatedAtUtc);

public sealed record ContextMemorySearchResponse(
    int SchemaVersion,
    string SearchMode,
    IReadOnlyList<ContextMemorySearchResult> Results,
    string? Warning = null);

public sealed record ContextMemoryStoreResponse(
    int SchemaVersion,
    string MemoryId,
    DateTime CreatedAtUtc,
    bool HasVector,
    string? Warning = null);
