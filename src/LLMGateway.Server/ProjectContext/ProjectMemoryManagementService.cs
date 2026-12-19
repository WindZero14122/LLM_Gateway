using System.Text;
using System.Security.Cryptography;
using System.ComponentModel;
using LLMGateway.Infrastructure;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;

namespace LLMGateway.Server.ProjectContext;

public sealed record ProjectMemoryCredentialInfo(
    string Id,
    string ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    bool IsActive,
    bool IsExpired,
    bool IsRevoked,
    DateTime CreatedAtUtc,
    DateTime? ExpiresAtUtc);

public sealed record ProjectMemoryCredentialIssue(
    ProjectMemoryCredentialInfo Credential,
    string RawKey);

/// <summary>
/// Host-local project-memory administration. MCP callers continue to use
/// ProjectContextService with project credentials; the desktop UI uses this
/// service so it does not need to fabricate a session or credential.
/// </summary>
public sealed class ProjectMemoryManagementService(
    IProjectContextRepository repository,
    IProjectContextEmbedder embedder,
    ProjectCatalogSynchronizer? catalogSynchronizer = null,
    IReversibleSecretProtector? secretProtector = null)
{
    private const int MaxCredentialNameLength = 255;

    private readonly IProjectContextRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly IProjectContextEmbedder _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
    private readonly ProjectCatalogSynchronizer? _catalogSynchronizer = catalogSynchronizer;

    public async Task<(IReadOnlyList<ContextProject> Projects, ProjectCatalogSyncResult? Sync, ProjectContextError? Error)> ListProjectsAsync(
        CancellationToken cancellationToken = default)
    {
        ProjectCatalogSyncResult? sync = null;
        if (_catalogSynchronizer is not null)
        {
            try
            {
                sync = await _catalogSynchronizer.SynchronizeAllAsync(Environment.MachineName, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return (Array.Empty<ContextProject>(), sync,
                    new ProjectContextError(ProjectContextErrorCodes.InvalidArgument,
                        "Could not reconcile sidebar projects into project memory: " + exception.Message));
            }
        }

        try
        {
            var projects = await _repository.ListProjectsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return (projects, sync, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (Array.Empty<ContextProject>(), sync,
                new ProjectContextError(ProjectContextErrorCodes.InvalidArgument,
                    "Could not read project memory projects: " + exception.Message));
        }
    }

    public async Task<(IReadOnlyList<ProjectMemoryCredentialInfo>? Credentials, ProjectContextError? Error)> ListCredentialsAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return (null, Invalid("ProjectId is required."));
        if (await _repository.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
            return (null, Invalid("Project was not found."));

        var credentials = await _repository.ListCredentialsAsync(projectId, cancellationToken).ConfigureAwait(false);
        var nowUtc = DateTime.UtcNow;
        return (credentials.Select(credential => ToCredentialInfo(credential, nowUtc)).ToArray(), null);
    }

    public async Task<(IReadOnlyList<ContextWorkspace>? Workspaces, ProjectContextError? Error)> ListWorkspacesAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return (null, Invalid("ProjectId is required."));
        if (await _repository.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
            return (null, Invalid("Project was not found."));

        return (await _repository.ListWorkspacesAsync(projectId, cancellationToken).ConfigureAwait(false), null);
    }

    public Task<(ProjectMemoryCredentialIssue? Credential, ProjectContextError? Error)> IssueCredentialAsync(
        string projectId, string name, DateTime? expiresAtUtc = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<(ProjectMemoryCredentialIssue?, ProjectContextError?)>((null,
            Invalid("Project-bound issuance has been retired; create a new Project Memory MCP credential.")));

    public async Task<(ProjectMemoryCredentialIssue? Credential, ProjectContextError? Error)> IssueUnboundCredentialAsync(
        string name, DateTime? expiresAtUtc = null, CancellationToken cancellationToken = default)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > MaxCredentialNameLength)
            return (null, Invalid("A valid credential name is required."));
        if (secretProtector is null) return (null, Invalid("Secure local credential storage is unavailable."));
        var (rawKey, hash) = new ProjectContextCredentialService().GenerateCredential(unbound: true);
        string envelope;
        try { envelope = secretProtector.Protect(rawKey); }
        catch (Exception error) when (IsProtectionFailure(error))
        { return (null, Invalid("Could not save this credential securely for this Windows user.")); }
        if (string.IsNullOrWhiteSpace(envelope)) return (null, Invalid("Secure local credential storage is unavailable."));
        var row = await repository.CreateUnboundCredentialAsync(trimmed, hash, ProjectContextScopes.DefaultScopes,
            envelope, expiresAtUtc, cancellationToken).ConfigureAwait(false);
        return (new ProjectMemoryCredentialIssue(ToUnboundInfo(row), rawKey), null);
    }

    public async Task<IReadOnlyList<ProjectMemoryCredentialInfo>> ListUnboundCredentialsAsync(CancellationToken cancellationToken = default) =>
        (await repository.ListUnboundCredentialsAsync(cancellationToken).ConfigureAwait(false)).Select(ToUnboundInfo).ToArray();

    public Task<bool> RevokeUnboundCredentialAsync(string credentialId, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(credentialId) ? Task.FromResult(false) : repository.RevokeUnboundCredentialAsync(credentialId, cancellationToken);

    public async Task<(string? RawKey, ProjectContextError? Error)> RevealUnboundCredentialAsync(
        string credentialId, CancellationToken cancellationToken = default)
    {
        var unavailable = Invalid("This credential cannot be viewed on this Windows account.");
        if (secretProtector is null || string.IsNullOrWhiteSpace(credentialId)) return (null, unavailable);
        var (envelope, hash) = await repository.GetRevealableUnboundCredentialAsync(credentialId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(envelope) || string.IsNullOrWhiteSpace(hash)) return (null, unavailable);
        try
        {
            var raw = secretProtector.Unprotect(envelope);
            cancellationToken.ThrowIfCancellationRequested();
            return ProjectContextCredentialService.VerifyCredential(raw, hash) ? (raw, null) : (null, unavailable);
        }
        catch (Exception error) when (IsProtectionFailure(error)) { return (null, unavailable); }
    }

    private static ProjectMemoryCredentialInfo ToUnboundInfo(UnboundMcpCredential row)
    {
        var expired = row.ExpiresAtUtc is { } expiry && expiry <= DateTime.UtcNow;
        return new(row.Id, string.Empty, row.Name, row.Scopes, !expired, expired, false, row.CreatedAtUtc, row.ExpiresAtUtc);
    }

    // Host-local only: do not map this method to an HTTP or MCP endpoint.
    public async Task<(string? RawKey, ProjectContextError? Error)> RevealCredentialAsync(
        string projectId, string credentialId, CancellationToken cancellationToken = default)
    {
        var unavailable = Invalid("This credential cannot be viewed on this Windows account. It may have been generated before viewing was supported.");
        if (secretProtector is null || string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(credentialId))
            return (null, unavailable);
        var (envelope, keyHash) = await _repository.GetRevealableCredentialAsync(
            projectId, credentialId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(envelope) || string.IsNullOrWhiteSpace(keyHash))
            return (null, unavailable);
        try
        {
            var rawKey = secretProtector.Unprotect(envelope);
            cancellationToken.ThrowIfCancellationRequested();
            return ProjectContextCredentialService.VerifyCredential(rawKey, keyHash) ? (rawKey, null) : (null, unavailable);
        }
        catch (Exception error) when (IsProtectionFailure(error))
        {
            return (null, unavailable);
        }
    }

    private static bool IsProtectionFailure(Exception error) =>
        error is CryptographicException or Win32Exception or PlatformNotSupportedException or FormatException or ArgumentException;

    public async Task<(bool Revoked, ProjectContextError? Error)> RevokeCredentialAsync(
        string projectId,
        string credentialId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(credentialId))
            return (false, Invalid("ProjectId and CredentialId are required."));
        if (await _repository.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
            return (false, Invalid("Project was not found."));

        var credential = await _repository.GetCredentialByIdAsync(credentialId, cancellationToken).ConfigureAwait(false);
        if (credential is null)
            return (false, Invalid("Credential was not found in this project."));
        if (!string.Equals(credential.ProjectId, projectId, StringComparison.Ordinal))
            return (false, new ProjectContextError(ProjectContextErrorCodes.ScopeMismatch,
                "Credential does not belong to the selected project."));
        if (!credential.IsActive)
            return (false, Invalid("Credential has already been revoked."));

        var revoked = await _repository.RevokeCredentialAsync(projectId, credentialId, cancellationToken).ConfigureAwait(false);
        return revoked
            ? (true, null)
            : (false, Invalid("Credential was not found in this project."));
    }

    public async Task<(ContextMemoryListResponse? Response, ProjectContextError? Error)> ListMemoriesAsync(
        string projectId,
        string? workspaceId = null,
        string? query = null,
        bool includeWorkspaceMemories = true,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return (null, Invalid("ProjectId is required."));
        if (await _repository.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
            return (null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, "Project was not found."));
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            var workspace = await _repository.GetWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            if (workspace is null || workspace.ProjectId != projectId)
                return (null, new ProjectContextError(ProjectContextErrorCodes.ScopeMismatch, "Workspace does not belong to the selected project."));
        }

        limit = Math.Clamp(limit, 1, ProjectContextConstants.MaxMemorySearchCandidates);
        var memories = await _repository.ListMemoriesAsync(
            projectId,
            workspaceId,
            includeWorkspaceMemories,
            ProjectContextConstants.MaxMemorySearchCandidates,
            cancellationToken).ConfigureAwait(false);
        var normalizedQuery = query?.Trim();
        var selected = string.IsNullOrWhiteSpace(normalizedQuery)
            ? memories
            : memories.Where(item =>
                item.Content.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
                item.Tags.Any(tag => tag.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        return (new ContextMemoryListResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            selected.Take(limit).ToArray()), null);
    }

    public async Task<(ContextMemoryStoreResponse? Response, ProjectContextError? Error)> StoreMemoryAsync(
        string projectId,
        string content,
        string scope,
        string? workspaceId,
        string[]? tags,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return (null, Invalid("ProjectId is required."));
        if (scope is not ("project" or "workspace"))
            return (null, Invalid("Memory scope must be project or workspace."));
        if (string.IsNullOrWhiteSpace(content) ||
            Encoding.UTF8.GetByteCount(content) > ProjectContextConstants.MaxMemoryContentBytes)
            return (null, Invalid("Content is required and must be at most 16 KiB in UTF-8."));
        if (tags is { Length: > ProjectContextConstants.MaxMemoryTags } ||
            tags?.Any(tag => tag is not null && tag.Trim().Length > ProjectContextConstants.MaxMemoryTagLength) == true)
            return (null, Invalid("Memory tags are limited to 32 values of at most 64 characters."));
        if (await _repository.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
            return (null, Invalid("Project was not found."));

        string? effectiveWorkspaceId = null;
        if (scope == "workspace")
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
                return (null, Invalid("WorkspaceId is required for workspace-scoped memories."));
            var workspace = await _repository.GetWorkspaceAsync(workspaceId, cancellationToken).ConfigureAwait(false);
            if (workspace is null || workspace.ProjectId != projectId)
                return (null, new ProjectContextError(ProjectContextErrorCodes.ScopeMismatch, "Workspace does not belong to the selected project."));
            effectiveWorkspaceId = workspace.Id;
        }

        float[]? embedding = null;
        string? modelKey = null;
        string? warning = null;
        try
        {
            (embedding, modelKey, warning) = await _embedder.GenerateAsync(content, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            warning = ProjectContextErrorCodes.EmbeddingFailed;
        }

        var item = await _repository.StoreMemoryAsync(
            projectId,
            effectiveWorkspaceId,
            null,
            content,
            modelKey,
            embedding,
            tags,
            cancellationToken).ConfigureAwait(false);
        return (new ContextMemoryStoreResponse(
            ProjectContextConstants.CurrentSchemaVersion,
            item.Id,
            item.CreatedAtUtc,
            item.EmbeddingDimensions > 0,
            warning), null);
    }

    public async Task<(bool Forgotten, ProjectContextError? Error)> ForgetMemoryAsync(
        string projectId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(memoryId))
            return (false, Invalid("ProjectId and MemoryId are required."));
        var forgotten = await _repository.ForgetMemoryAsync(projectId, memoryId, cancellationToken).ConfigureAwait(false);
        return forgotten
            ? (true, null)
            : (false, new ProjectContextError(ProjectContextErrorCodes.MemoryNotFound, "Memory was not found in this project."));
    }

    public async Task<(ContextProject? Project, ContextWorkstream? Workstream, ProjectContextError? Error)> CreateProjectAsync(
        string name,
        string rootPath,
        string machineId,
        string? inspirationProjectId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return (null, null, Invalid("Project name is required."));
        if (string.IsNullOrWhiteSpace(rootPath) || !Path.IsPathFullyQualified(rootPath))
            return (null, null, Invalid("Workspace root must be an absolute path."));
        if (string.IsNullOrWhiteSpace(machineId))
            return (null, null, Invalid("Machine ID is required."));

        var pathProbe = ProjectPathPolicy.ResolveForEnumeration(rootPath, string.Empty);
        if (!pathProbe.Allowed)
            return (null, null, new ProjectContextError(ProjectContextErrorCodes.InvalidArgument, pathProbe.Message ?? "Workspace root is not safe."));

        ContextProject project;
        ContextWorkspace workspace;
        ContextWorkstream workstream;
        if (string.IsNullOrWhiteSpace(inspirationProjectId) && _catalogSynchronizer is not null)
        {
            var created = await _catalogSynchronizer.CreateProjectAsync(
                name.Trim(), Path.GetFullPath(rootPath), machineId.Trim(), cancellationToken).ConfigureAwait(false);
            project = await LoadCreatedProjectAsync(created, cancellationToken).ConfigureAwait(false);
            workspace = await LoadCreatedWorkspaceAsync(created, cancellationToken).ConfigureAwait(false);
            workstream = await LoadCreatedWorkstreamAsync(created, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(inspirationProjectId) && _catalogSynchronizer is not null)
        {
            var sync = await _catalogSynchronizer.SynchronizeProjectAsync(
                inspirationProjectId.Trim(), machineId.Trim(), cancellationToken).ConfigureAwait(false);
            if (sync.Warnings is { Count: > 0 })
                return (null, null, Invalid(string.Join(" ", sync.Warnings)));
            project = await LoadProjectAsync(inspirationProjectId.Trim(), "Sidebar project was not imported into project memory.", cancellationToken).ConfigureAwait(false);
            workspace = await LoadWorkspaceAsync(project, rootPath, cancellationToken).ConfigureAwait(false);
            workstream = await LoadDefaultWorkstreamAsync(project, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            project = await _repository.CreateProjectAsync(name.Trim(), cancellationToken: cancellationToken).ConfigureAwait(false);
            workspace = await _repository.RegisterWorkspaceAsync(project.Id, machineId.Trim(), Path.GetFullPath(rootPath), cancellationToken).ConfigureAwait(false);
            workstream = await _repository.CreateWorkstreamAsync(
                project.Id,
                "Main Development",
                $"Active focus for {name.Trim()}",
                "Development",
                new[] { "general" },
                new[] { "Focused verification complete", "Changes documented" },
                workspaceId: workspace.Id,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            project = await UpdateDefaultWorkstreamAsync(project, workstream.Id, cancellationToken).ConfigureAwait(false);
        }
        return (project, workstream, null);
    }

    public Task<(ContextProject? Project, ContextWorkstream? Workstream, ProjectContextError? Error)> CreateProjectAsync(
        string name,
        string rootPath,
        string machineId,
        CancellationToken cancellationToken) =>
        CreateProjectAsync(name, rootPath, machineId, inspirationProjectId: null, cancellationToken);

    private async Task<ContextProject> LoadCreatedProjectAsync(
        ProjectCatalogCreateResult created,
        CancellationToken cancellationToken) =>
        await LoadProjectAsync(created.ContextProjectId, "Project was not created in project memory.", cancellationToken)
            .ConfigureAwait(false);

    private async Task<ContextWorkspace> LoadCreatedWorkspaceAsync(
        ProjectCatalogCreateResult created,
        CancellationToken cancellationToken)
    {
        var workspace = await _repository.GetWorkspaceAsync(created.WorkspaceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Project workspace was not created.");
        if (workspace.ProjectId != created.ContextProjectId)
            throw new InvalidOperationException("Project workspace was not linked to the created project.");
        return workspace;
    }

    private async Task<ContextWorkstream> LoadCreatedWorkstreamAsync(
        ProjectCatalogCreateResult created,
        CancellationToken cancellationToken)
    {
        var workstream = await _repository.GetWorkstreamAsync(created.WorkstreamId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Project focus was not created.");
        if (workstream.ProjectId != created.ContextProjectId || workstream.Status != ProjectContextWorkstreamStatus.Active)
            throw new InvalidOperationException("Project focus was not active or linked to the created project.");
        return workstream;
    }

    private async Task<ContextProject> LoadProjectAsync(
        string projectId,
        string missingMessage,
        CancellationToken cancellationToken) =>
        await _repository.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(missingMessage);

    private async Task<ContextWorkspace> LoadWorkspaceAsync(
        ContextProject project,
        string rootPath,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizePathKey(rootPath);
        return (await _repository.ListWorkspacesAsync(project.Id, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.NormalizedRootPath == normalizedPath)
            ?? throw new InvalidOperationException("Sidebar project folder was not registered as a workspace.");
    }

    private async Task<ContextWorkstream> LoadDefaultWorkstreamAsync(
        ContextProject project,
        CancellationToken cancellationToken) =>
        (await _repository.ListWorkstreamsAsync(project.Id, activeOnly: true, cancellationToken).ConfigureAwait(false))
        .FirstOrDefault(item => item.Id == project.DefaultWorkstreamId)
        ?? throw new InvalidOperationException("Project focus was not initialized.");

    private async Task<ContextProject> UpdateDefaultWorkstreamAsync(
        ContextProject project,
        string workstreamId,
        CancellationToken cancellationToken) =>
        await _repository.UpdateProjectAsync(
            project.Id,
            project.Revision,
            newName: null,
            newDefaultWorkstreamId: workstreamId,
            cancellationToken: cancellationToken).ConfigureAwait(false);

    private static ProjectContextError Invalid(string message) =>
        new(ProjectContextErrorCodes.InvalidArgument, message);

    private static ProjectMemoryCredentialInfo ToCredentialInfo(ContextCredential credential, DateTime nowUtc)
    {
        var isExpired = credential.ExpiresAtUtc is { } expiresAtUtc && expiresAtUtc <= nowUtc;
        return new ProjectMemoryCredentialInfo(
            credential.Id,
            credential.ProjectId,
            credential.Name,
            credential.Scopes.ToArray(),
            credential.IsActive && !isExpired,
            isExpired,
            !credential.IsActive,
            credential.CreatedAtUtc,
            credential.ExpiresAtUtc);
    }

    private static string NormalizePathKey(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
}
