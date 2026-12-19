using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

public sealed class ProjectContextProjectRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Revision { get; set; } = 1;
    public string? DefaultWorkstreamId { get; set; }
    public bool IsArchived { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class ProjectContextWorkspaceRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public string RootPath { get; set; } = string.Empty;
    public string NormalizedRootPath { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public bool IsCatalogManaged { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class ProjectContextWorkstreamRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Objective { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
    public string ScopeJson { get; set; } = "[]";
    public string AcceptanceCriteriaJson { get; set; } = "[]";
    public string? TargetBranch { get; set; }
    public string? ConfirmedPlan { get; set; }
    public string? WorkspaceId { get; set; }
    public int Revision { get; set; } = 1;
    public int Status { get; set; } = (int)ProjectContextWorkstreamStatus.Active;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class ProjectContextSessionRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string WorkspaceId { get; set; } = string.Empty;
    public string? WorkstreamId { get; set; }
    public string CredentialId { get; set; } = string.Empty;
    public string ClientSessionKey { get; set; } = string.Empty;
    public string HarnessName { get; set; } = string.Empty;
    public int SchemaVersion { get; set; } = 1;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime LastActiveAtUtc { get; set; }
}

public sealed class ProjectContextDocumentRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int SourceKind { get; set; } = (int)DocumentSourceKind.RepositoryFile;
    public string? RelativePath { get; set; }
    public string? TextRevisionId { get; set; }
    public int ReadMode { get; set; } = (int)DocumentReadMode.Always;
    public string ApplicablePhasesJson { get; set; } = "[]";
    public string ApplicableModuleTagsJson { get; set; } = "[]";
    public string ApplicablePathPrefixesJson { get; set; } = "[]";
    public int Revision { get; set; } = 1;
    public bool IsArchived { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class ProjectContextTextRevisionRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string ContentSha256 { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class ProjectContextCheckpointRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? WorkstreamId { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string? SupersedesId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class ProjectContextProposalRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? WorkstreamId { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public int TargetKind { get; set; }
    public string? TargetId { get; set; }
    public int ExpectedRevision { get; set; }
    public string ProposedPayloadJson { get; set; } = "{}";
    public string Justification { get; set; } = string.Empty;
    public int Status { get; set; } = (int)ProposalStatus.Pending;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ProcessedAtUtc { get; set; }
}

public sealed class ProjectContextCredentialRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public string? ProtectedRawKey { get; set; }
    public string ScopesJson { get; set; } = "[]";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
}

public sealed class UnboundMcpCredentialRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public string ProtectedRawKey { get; set; } = string.Empty;
    public string ScopesJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
}

public sealed class ProjectContextEventRow
{
    public long Cursor { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    public string? WorkstreamId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public int? EntityRevision { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public DateTime CreatedAtUtc { get; set; }
}


public sealed class ProjectContextMemoryItemRow
{
    public string Id { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string? WorkspaceId { get; set; }
    public string? WorkstreamId { get; set; }
    public string Content { get; set; } = string.Empty;
    public string EmbeddingJson { get; set; } = "[]";
    public string? EmbeddingModelKey { get; set; }
    public int EmbeddingDimensions { get; set; }
    public string TagsJson { get; set; } = "[]";
    public bool IsArchived { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
