using System.ComponentModel;
using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

internal static class ProjectContextToolError
{
    public static string Format(ProjectContextError error, string? projectId = null)
    {
        var guidance = error.Code switch
        {
            ProjectContextErrorCodes.WorkspaceNotRegistered =>
                "Register this absolute workspace root under the authorized project in Gateway > Project Memory (create the project if none exists), then retry with workspacePath or the returned workspace ID.",
            ProjectContextErrorCodes.WorkstreamSelectionRequired =>
                "Pass one WorkstreamId from AvailableCandidates or make one active workstream the project default.",
            _ when string.IsNullOrWhiteSpace(projectId) =>
                "The project context credential is not associated with a project.",
            _ => null
        };
        var payload = new
        {
            code = error.Code,
            message = error.Message,
            projectId,
            guidance,
            details = error.Details
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = false });
    }
}

public static class ProjectContextMcpConstants
{
    public const string OpenToolName = "project_context_open";
    public const string ReadDocumentToolName = "project_document_read";
    public const string ChangesToolName = "project_context_changes";
    public const string AppendCheckpointToolName = "project_checkpoint_append";
    public const string ProposeChangeToolName = "project_change_propose";
    public const string StoreMemoryToolName = "project_memory_store";
    public const string SearchMemoryToolName = "project_memory_search";
    public const string ForgetMemoryToolName = "project_memory_forget";

    public static readonly HashSet<string> AllToolNames = new(StringComparer.Ordinal)
    {
        OpenToolName,
        ReadDocumentToolName,
        ChangesToolName,
        AppendCheckpointToolName,
        ProposeChangeToolName,
        StoreMemoryToolName,
        SearchMemoryToolName,
        ForgetMemoryToolName
    };
}

[McpServerToolType]
public sealed class ProjectContextTools(
    ProjectContext.ProjectContextService service,
    IProjectContextRepository? repository = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly ProjectContext.ProjectContextService _service = service ?? throw new ArgumentNullException(nameof(service));

    [McpServerTool(Name = ProjectContextMcpConstants.OpenToolName, Title = "Open Project Context")]
    [Description("Call first with a registered workspacePath or workspaceId. Optionally pass projectId to disambiguate a workspace path. This credential does not pick a project or workspace. Returns core standards, current objective, latest checkpoint and handoff workflow.")]
    public async Task<string> OpenContextAsync(
        [Description("Registered workspace ID; omit when passing workspacePath.")] string? workspaceId = null,
        [Description("Optional stable key for this session; omit for a fresh session.")] string? clientSessionKey = null,
        string? workstreamId = null,
        string? task = null,
        string? phase = null,
        string[]? moduleTags = null,
        string[]? targetPaths = null,
        string? harnessName = null,
        [Description("Absolute registered workspace root on the gateway host; pass this instead of workspaceId.")] string? workspacePath = null,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var token = GetUnboundCredential();
        if (repository is null) throw new InvalidOperationException("Project context is unavailable.");
        if (string.IsNullOrWhiteSpace(workspaceId) == string.IsNullOrWhiteSpace(workspacePath))
            throw new ModelContextProtocol.McpException("Pass exactly one registered workspace ID or absolute workspace path.");
        if (!string.IsNullOrWhiteSpace(workspacePath) && !Path.IsPathFullyQualified(workspacePath))
            throw new ModelContextProtocol.McpException("Use an absolute registered workspace path.");
        IReadOnlyList<ContextWorkspace> candidates;
        try { candidates = await repository.ResolveRegisteredWorkspacesAsync(workspaceId, workspacePath, projectId, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new ModelContextProtocol.McpException("Use a valid absolute registered workspace path."); }
        if (candidates.Count != 1)
            throw new ModelContextProtocol.McpException(candidates.Count == 0
                ? "Workspace is not available in the selected project. Choose a registered active workspace in Gateway."
                : "Workspace path matches multiple projects or workspaces. Pass projectId or workspaceId.");
        var workspace = candidates[0];
        var credential = Scope(token, workspace.ProjectId);
        workspaceId = workspace.Id;
        workspacePath = null;
        var request = new ProjectContextOpenRequest(
            workspaceId,
            workstreamId,
            task,
            phase,
            moduleTags,
            targetPaths,
            clientSessionKey,
            harnessName,
            workspacePath);

        var (response, error) = await _service.OpenAsync(credential, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));
        return JsonSerializer.Serialize(response, JsonOptions);
    }

    private static UnboundMcpCredential GetUnboundCredential() =>
        ProjectContextMcpAccessFilter.CurrentState?.UnboundCredential
        ?? throw new ModelContextProtocol.McpException("A current Project Memory MCP credential is required.");

    private static ContextCredential Scope(UnboundMcpCredential token, string projectId) =>
        new(token.Id, projectId, token.Name, token.KeyHash, token.Scopes, true, token.CreatedAtUtc, token.ExpiresAtUtc);

    private async Task<ContextCredential> ResolveSessionCredentialAsync(string sessionId, CancellationToken cancellationToken)
    {
        var token = GetUnboundCredential();
        if (repository is null) throw new InvalidOperationException("Project context is unavailable.");
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ModelContextProtocol.McpException("Open project context first and pass the returned session ID.");
        var session = await repository.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.CredentialId != token.Id)
            throw new ModelContextProtocol.McpException("Session is unavailable. Open project context with this credential.");
        var active = await repository.ResolveRegisteredWorkspacesAsync(session.WorkspaceId, null, session.ProjectId, cancellationToken).ConfigureAwait(false);
        if (active.Count != 1)
            throw new ModelContextProtocol.McpException("Session is unavailable. Open context in an active registered workspace.");
        return Scope(token, session.ProjectId);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ReadDocumentToolName, Title = "Read Project Document")]
    public async Task<string> ReadDocumentAsync(
        string sessionId,
        string documentId,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        var credential = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var request = new ProjectDocumentReadRequest(sessionId, documentId, pageToken);
        var (response, error) = await _service.ReadDocumentAsync(credential, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));

        return JsonSerializer.Serialize(response, JsonOptions);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ChangesToolName, Title = "Get Project Context Changes")]
    public async Task<string> GetChangesAsync(
        string sessionId,
        long afterCursor,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var credential = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var request = new ProjectContextChangesRequest(sessionId, afterCursor, limit);
        var (response, error) = await _service.GetChangesAsync(credential, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));

        return JsonSerializer.Serialize(response, JsonOptions);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.AppendCheckpointToolName, Title = "Append Project Checkpoint")]
    public async Task<string> AppendCheckpointAsync(
        string sessionId,
        string idempotencyKey,
        string summary,
        string[]? completed = null,
        string[]? remaining = null,
        string[]? blockers = null,
        string[]? nextSteps = null,
        string[]? changedPaths = null,
        CancellationToken cancellationToken = default)
    {
        var credential = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var payload = new CheckpointPayload(
            summary,
            completed ?? Array.Empty<string>(),
            remaining ?? Array.Empty<string>(),
            blockers ?? Array.Empty<string>(),
            nextSteps ?? Array.Empty<string>(),
            changedPaths ?? Array.Empty<string>(),
            Array.Empty<CheckpointEvidence>(),
            null);

        var request = new ProjectCheckpointAppendRequest(sessionId, idempotencyKey, payload);
        var (response, error) = await _service.AppendCheckpointAsync(credential, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));

        return JsonSerializer.Serialize(response, JsonOptions);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ProposeChangeToolName, Title = "Propose Project Change")]
    public async Task<string> ProposeChangeAsync(
        string sessionId,
        string idempotencyKey,
        int targetKind,
        string proposedPayloadJson,
        string justification,
        int expectedRevision,
        string? targetId = null,
        CancellationToken cancellationToken = default)
    {
        var credential = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var request = new ProjectChangeProposeRequest(
            sessionId,
            idempotencyKey,
            (ProposalTargetKind)targetKind,
            targetId,
            expectedRevision,
            proposedPayloadJson,
            justification);

        var (response, error) = await _service.ProposeChangeAsync(credential, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));

        return JsonSerializer.Serialize(response, JsonOptions);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.StoreMemoryToolName, Title = "Store Project Vector Memory")]
    [Description("Store durable project knowledge or workspace notes. Approved project standards tagged development-standard appear in the startup bundle.")]
    public async Task<string> StoreMemoryAsync(
        string sessionId,
        string content,
        string[]? tags = null,
        [Description("workspace (default) binds to this workspace; project shares with every workspace.")] string scope = "workspace",
        CancellationToken cancellationToken = default)
    {
        var credential = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var (response, error) = await _service.StoreMemoryAsync(
            credential,
            sessionId,
            content,
            tags,
            cancellationToken,
            scope).ConfigureAwait(false);

        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));

        return JsonSerializer.Serialize(response, JsonOptions);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.SearchMemoryToolName, Title = "Search Project Vector Memories")]
    [Description("Search the project. Workspace filtering includes both the current workspace and project-shared memories.")]
    public async Task<string> SearchMemoriesAsync(
        string sessionId,
        string query,
        int limit = 10,
        float minScore = 0.0f,
        bool restrictToWorkspace = false,
        CancellationToken cancellationToken = default)
    {
        var credential = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var (response, error) = await _service.SearchMemoriesAsync(
            credential,
            sessionId,
            query,
            limit,
            minScore,
            restrictToWorkspace,
            cancellationToken).ConfigureAwait(false);

        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));

        return JsonSerializer.Serialize(response, JsonOptions);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ForgetMemoryToolName, Title = "Forget Project Memory")]
    public async Task<string> ForgetMemoryAsync(
        string sessionId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        var credential = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var (response, error) = await _service.ForgetMemoryAsync(
            credential,
            sessionId,
            memoryId,
            cancellationToken).ConfigureAwait(false);
        if (error is not null)
            throw new InvalidOperationException(ProjectContextToolError.Format(error, credential.ProjectId));

        return JsonSerializer.Serialize(new { forgotten = response }, JsonOptions);
    }

}
