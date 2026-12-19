namespace LLMGateway.Core.ProjectContext;

public interface IProjectContextRepository
{
    Task<ContextProject?> GetProjectAsync(string projectId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContextProject>> ListProjectsAsync(bool includeArchived = false, CancellationToken cancellationToken = default);
    Task<ContextProject> CreateProjectAsync(string name, string? defaultWorkstreamId = null, CancellationToken cancellationToken = default);
    Task<ContextProject> UpdateProjectAsync(string projectId, int expectedRevision, string? newName, string? newDefaultWorkstreamId, bool? isArchived = null, CancellationToken cancellationToken = default);

    Task<ContextWorkspace?> GetWorkspaceAsync(string workspaceId, CancellationToken cancellationToken = default);
    Task<ContextWorkspace?> FindWorkspaceByPathAsync(string rootPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContextWorkspace>> ListWorkspacesAsync(string projectId, CancellationToken cancellationToken = default);
    Task<ContextWorkspace> RegisterWorkspaceAsync(string projectId, string machineId, string rootPath, CancellationToken cancellationToken = default);
    Task<bool> SetWorkspaceActiveAsync(string workspaceId, bool isActive, CancellationToken cancellationToken = default);

    Task<ContextWorkstream?> GetWorkstreamAsync(string workstreamId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContextWorkstream>> ListWorkstreamsAsync(string projectId, bool activeOnly = true, CancellationToken cancellationToken = default);
    Task<ContextWorkstream> CreateWorkstreamAsync(
        string projectId,
        string title,
        string objective,
        string phase,
        IReadOnlyList<string> scope,
        IReadOnlyList<string> acceptanceCriteria,
        string? targetBranch = null,
        string? confirmedPlan = null,
        string? workspaceId = null,
        CancellationToken cancellationToken = default);
    Task<ContextWorkstream> UpdateWorkstreamAsync(
        string workstreamId,
        int expectedRevision,
        string? title = null,
        string? objective = null,
        string? phase = null,
        IReadOnlyList<string>? scope = null,
        IReadOnlyList<string>? acceptanceCriteria = null,
        string? targetBranch = null,
        string? confirmedPlan = null,
        ProjectContextWorkstreamStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<ContextSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<ContextSession?> FindSessionByClientKeyAsync(string credentialId, string clientSessionKey, CancellationToken cancellationToken = default);
    Task<ContextSession> CreateSessionAsync(
        string projectId,
        string workspaceId,
        string? workstreamId,
        string credentialId,
        string clientSessionKey,
        string harnessName,
        int schemaVersion,
        CancellationToken cancellationToken = default);
    Task TouchSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<ContextDocument?> GetDocumentAsync(string documentId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContextDocument>> ListDocumentsAsync(string projectId, bool activeOnly = true, CancellationToken cancellationToken = default);
    Task<ContextDocument> UpsertDocumentAsync(
        string projectId,
        string title,
        DocumentSourceKind sourceKind,
        string? relativePath,
        string? textRevisionId,
        DocumentReadMode readMode,
        IReadOnlyList<string> applicablePhases,
        IReadOnlyList<string> applicableModuleTags,
        IReadOnlyList<string> applicablePathPrefixes,
        int? expectedRevision = null,
        string? documentId = null,
        CancellationToken cancellationToken = default);
    Task<bool> ArchiveDocumentAsync(string documentId, int expectedRevision, CancellationToken cancellationToken = default);

    Task<string> SaveGatewayTextRevisionAsync(string projectId, string content, CancellationToken cancellationToken = default);
    Task<string?> GetGatewayTextRevisionAsync(string textRevisionId, CancellationToken cancellationToken = default);

    Task<ContextCheckpoint> AppendCheckpointAsync(
        string projectId,
        string? workstreamId,
        string sessionId,
        string idempotencyKey,
        CheckpointPayload payload,
        string? supersedesId = null,
        CancellationToken cancellationToken = default);
    Task<ContextCheckpoint?> GetLatestCheckpointAsync(string projectId, string? workstreamId, CancellationToken cancellationToken = default);
    Task<ContextCheckpoint?> FindCheckpointByIdempotencyKeyAsync(string projectId, string credentialId, string idempotencyKey, CancellationToken cancellationToken = default);

    Task<ContextProposal> CreateProposalAsync(
        string projectId,
        string? workstreamId,
        string sessionId,
        string idempotencyKey,
        ProposalTargetKind targetKind,
        string? targetId,
        int expectedRevision,
        string proposedPayloadJson,
        string justification,
        CancellationToken cancellationToken = default);
    Task<ContextProposal?> FindProposalByIdempotencyKeyAsync(string projectId, string credentialId, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<ContextProposal?> GetProposalAsync(string proposalId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContextProposal>> ListProposalsAsync(string projectId, ProposalStatus? status = null, CancellationToken cancellationToken = default);
    Task<ContextProposal> ProcessProposalAsync(string proposalId, ProposalStatus status, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ContextWorkspace>> ResolveRegisteredWorkspacesAsync(string? workspaceId, string? rootPath, string? projectId, CancellationToken cancellationToken);
    Task<UnboundMcpCredential?> GetUnboundCredentialByHashAsync(string keyHash, CancellationToken cancellationToken);
    Task<IReadOnlyList<UnboundMcpCredential>> ListUnboundCredentialsAsync(CancellationToken cancellationToken);
    Task<UnboundMcpCredential> CreateUnboundCredentialAsync(string name, string keyHash, IReadOnlyList<string> scopes, string protectedRawKey, DateTime? expiresAtUtc, CancellationToken cancellationToken);
    Task<(string? Envelope, string? KeyHash)> GetRevealableUnboundCredentialAsync(string credentialId, CancellationToken cancellationToken);
    Task<bool> RevokeUnboundCredentialAsync(string credentialId, CancellationToken cancellationToken);

    Task<ContextCredential?> GetCredentialByHashAsync(string keyHash, CancellationToken cancellationToken = default);
    Task<ContextCredential?> GetCredentialByIdAsync(string credentialId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ContextCredential>> ListCredentialsAsync(string projectId, CancellationToken cancellationToken = default);
    Task<ContextCredential> CreateCredentialAsync(
        string projectId,
        string name,
        string keyHash,
        IReadOnlyList<string> scopes,
        DateTime? expiresAtUtc = null,
        CancellationToken cancellationToken = default);
    Task<ContextCredential> CreateProtectedCredentialAsync(string projectId, string name, string keyHash,
        IReadOnlyList<string> scopes, string? protectedRawKey, DateTime? expiresAtUtc, CancellationToken cancellationToken);
    Task<(string? Envelope, string? KeyHash)> GetRevealableCredentialAsync(string projectId, string credentialId, CancellationToken cancellationToken);
    Task<bool> RevokeCredentialAsync(string projectId, string credentialId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ContextEvent>> GetEventsAsync(string projectId, long afterCursor, int limit = 50, CancellationToken cancellationToken = default);
    Task<long> GetLatestEventCursorAsync(string ProjectId, CancellationToken cancellationToken = default);

    Task<ContextMemoryItem> StoreMemoryAsync(
        string projectId,
        string? workspaceId,
        string? workstreamId,
        string content,
        string? embeddingModelKey,
        IReadOnlyList<float>? embedding,
        IReadOnlyList<string>? tags = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ContextMemorySearchResult>> SearchMemoriesAsync(
        string projectId,
        string embeddingModelKey,
        IReadOnlyList<float> queryEmbedding,
        int limit = 10,
        float minScore = 0.0f,
        string? workspaceId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ContextMemorySearchResult>> SearchMemoriesByTextAsync(
        string projectId,
        string queryText,
        int limit = 10,
        float minScore = 0.0f,
        string? workspaceId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ContextMemoryItem>> ListMemoriesAsync(
        string projectId,
        string? workspaceId = null,
        bool includeWorkspaceMemories = true,
        int limit = 200,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProjectCoreStandard>> ListCoreStandardsAsync(
        string projectId,
        CancellationToken cancellationToken = default);

    Task<bool> ForgetMemoryAsync(
        string projectId,
        string memoryId,
        CancellationToken cancellationToken = default);
}
