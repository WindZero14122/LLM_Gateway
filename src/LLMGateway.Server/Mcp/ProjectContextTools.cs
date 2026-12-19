using System.ComponentModel;
using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

internal static class ProjectContextToolError
{
    // Only controlled content is sent to the client. Never include error.Message,
    // error.Details or user-supplied context in the returned JSON.
    public static CallToolResult From(string code, string message, string guidance) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { code, message, guidance }) }] };

    public static CallToolResult Create(ProjectContextError error, bool missingWorkspace = false, bool missingSession = false)
    {
        var (code, message, guidance) = (error.Code, error.Message) switch
        {
            (ProjectContextErrorCodes.InvalidArgument, _) when missingWorkspace =>
                ("workspace_required", "A workspace is required.", "Pass workspaceId or the absolute registered workspacePath to project_context_open."),
            (ProjectContextErrorCodes.WorkspaceNotRegistered, _) or
            (ProjectContextErrorCodes.ScopeMismatch, "Workspace does not belong to the authorized project.") =>
                ("workspace_not_registered", "The workspace is not available for this credential.", "In Gateway > Project Memory, check that the selected project contains the registered active workspace."),
            (ProjectContextErrorCodes.InvalidArgument, _) when missingSession =>
                ("session_required", "A project context session is required.", "Call project_context_open first and pass the returned SessionId as sessionId."),
            (ProjectContextErrorCodes.SessionNotFound, _) or
            (ProjectContextErrorCodes.AccessDenied, "Session does not match caller credential.") =>
                ("session_not_found", "The session is not available for this credential.", "Call project_context_open with the same credential and use the newly returned SessionId."),
            (ProjectContextErrorCodes.AccessDenied, "Credential lacks context.read scope." or
                "Credential lacks checkpoint.append scope." or "Credential lacks proposal.create scope." or
                "Credential lacks memory.store scope." or "Credential lacks memory.read scope.") =>
                ("insufficient_scope", "The credential does not grant access to this operation.", "Use a credential with permission for this project operation."),
            (ProjectContextErrorCodes.AccessDenied, _) =>
                ("access_denied", "Access to this project operation was denied.", "Check the project and credential permissions in Gateway."),
            (ProjectContextErrorCodes.WorkstreamSelectionRequired, _) =>
                ("workstream_selection_required", "A workstream must be selected.", "Select an active workstream in Gateway and pass its ID, or set it as the project default."),
            (ProjectContextErrorCodes.ScopeMismatch, _) =>
                ("scope_mismatch", "The requested context is not available in this project scope.", "Check the workspace and workstream selection. Omit clientSessionKey when opening a fresh session."),
            (ProjectContextErrorCodes.InvalidArgument, _) =>
                ("invalid_argument", "One or more tool arguments are invalid.", "Check the tool's parameter names, formats and limits."),
            (ProjectContextErrorCodes.RevisionConflict, _) or (ProjectContextErrorCodes.IdempotencyConflict, _) =>
                ("conflict", "The change conflicts with the current project state.", "Refresh project context before retrying."),
            (ProjectContextErrorCodes.DocumentChanged, _) or (ProjectContextErrorCodes.DocumentUnavailable, _) or
            (ProjectContextErrorCodes.DocumentTooLarge, _) or (ProjectContextErrorCodes.CursorInvalid, _) or
            (ProjectContextErrorCodes.MemoryNotFound, _) or (ProjectContextErrorCodes.EmbeddingModelUnavailable, _) or
            (ProjectContextErrorCodes.EmbeddingFailed, _) =>
                (error.Code, "The requested project operation could not be completed.", "Refresh project context or check the applicable Gateway settings."),
            _ => ("project_operation_failed", "The requested project operation could not be completed.", "Try again or check the Gateway settings.")
        };
        return From(code, message, guidance);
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

    private static CallToolResult Success<T>(T response) => new()
    {
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(response, JsonOptions) }]
    };

    [McpServerTool(Name = ProjectContextMcpConstants.OpenToolName, Title = "Open Project Context")]
    [Description("Call first with a registered workspacePath or workspaceId. Optionally pass projectId to disambiguate a workspace path. This credential does not pick a project or workspace. Returns core standards, current objective, latest checkpoint and handoff workflow.")]
    public async Task<CallToolResult> OpenContextAsync(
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
        var token = ProjectContextMcpAccessFilter.CurrentState?.UnboundCredential;
        if (repository is null) throw new InvalidOperationException("Project context is unavailable.");
        if (token is null)
            return ProjectContextToolError.From("access_denied", "A current Project Memory MCP credential is required.", "Reconnect using a current Project Memory MCP credential.");
        if (string.IsNullOrWhiteSpace(workspaceId) == string.IsNullOrWhiteSpace(workspacePath))
            return ProjectContextToolError.Create(new(ProjectContextErrorCodes.InvalidArgument, ""), missingWorkspace:
                string.IsNullOrWhiteSpace(workspaceId) && string.IsNullOrWhiteSpace(workspacePath));
        if (!string.IsNullOrWhiteSpace(workspacePath) && !Path.IsPathFullyQualified(workspacePath))
            return ProjectContextToolError.Create(new(ProjectContextErrorCodes.InvalidArgument, ""));
        IReadOnlyList<ContextWorkspace> candidates;
        try { candidates = await repository.ResolveRegisteredWorkspacesAsync(workspaceId, workspacePath, projectId, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return ProjectContextToolError.Create(new(ProjectContextErrorCodes.InvalidArgument, "")); }
        if (candidates.Count != 1)
            return candidates.Count == 0 ? ProjectContextToolError.Create(new(ProjectContextErrorCodes.WorkspaceNotRegistered, ""))
                : ProjectContextToolError.From("workspace_ambiguous", "The workspace path matches more than one registered workspace.",
                    "Pass projectId or an exact workspaceId to select the workspace.");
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
            return ProjectContextToolError.Create(error);
        return Success(response);
    }

    private static ContextCredential Scope(UnboundMcpCredential token, string projectId) =>
        new(token.Id, projectId, token.Name, token.KeyHash, token.Scopes, true, token.CreatedAtUtc, token.ExpiresAtUtc);

    private async Task<(ContextCredential? Credential, CallToolResult? Error)> ResolveSessionCredentialAsync(string sessionId, CancellationToken cancellationToken)
    {
        var token = ProjectContextMcpAccessFilter.CurrentState?.UnboundCredential;
        if (repository is null) throw new InvalidOperationException("Project context is unavailable.");
        if (token is null)
            return (null, ProjectContextToolError.From("access_denied", "A current Project Memory MCP credential is required.", "Reconnect using a current Project Memory MCP credential."));
        if (string.IsNullOrWhiteSpace(sessionId))
            return (null, ProjectContextToolError.Create(new(ProjectContextErrorCodes.InvalidArgument, ""), missingSession: true));
        var session = await repository.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.CredentialId != token.Id)
            return (null, ProjectContextToolError.Create(new(ProjectContextErrorCodes.SessionNotFound, "")));
        var active = await repository.ResolveRegisteredWorkspacesAsync(session.WorkspaceId, null, session.ProjectId, cancellationToken).ConfigureAwait(false);
        if (active.Count != 1)
            return (null, ProjectContextToolError.Create(new(ProjectContextErrorCodes.SessionNotFound, "")));
        return (Scope(token, session.ProjectId), null);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ReadDocumentToolName, Title = "Read Project Document")]
    public async Task<CallToolResult> ReadDocumentAsync(
        string sessionId,
        string documentId,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        var (credential, sessionError) = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (sessionError is not null) return sessionError;

        var request = new ProjectDocumentReadRequest(sessionId, documentId, pageToken);
        var (response, error) = await _service.ReadDocumentAsync(credential!, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return ProjectContextToolError.Create(error);

        return Success(response);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ChangesToolName, Title = "Get Project Context Changes")]
    public async Task<CallToolResult> GetChangesAsync(
        string sessionId,
        long afterCursor,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var (credential, sessionError) = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (sessionError is not null) return sessionError;

        var request = new ProjectContextChangesRequest(sessionId, afterCursor, limit);
        var (response, error) = await _service.GetChangesAsync(credential!, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return ProjectContextToolError.Create(error);

        return Success(response);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.AppendCheckpointToolName, Title = "Append Project Checkpoint")]
    public async Task<CallToolResult> AppendCheckpointAsync(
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
        var (credential, sessionError) = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (sessionError is not null) return sessionError;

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
        var (response, error) = await _service.AppendCheckpointAsync(credential!, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return ProjectContextToolError.Create(error);

        return Success(response);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ProposeChangeToolName, Title = "Propose Project Change")]
    public async Task<CallToolResult> ProposeChangeAsync(
        string sessionId,
        string idempotencyKey,
        int targetKind,
        string proposedPayloadJson,
        string justification,
        int expectedRevision,
        string? targetId = null,
        CancellationToken cancellationToken = default)
    {
        var (credential, sessionError) = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (sessionError is not null) return sessionError;

        var request = new ProjectChangeProposeRequest(
            sessionId,
            idempotencyKey,
            (ProposalTargetKind)targetKind,
            targetId,
            expectedRevision,
            proposedPayloadJson,
            justification);

        var (response, error) = await _service.ProposeChangeAsync(credential!, request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return ProjectContextToolError.Create(error);

        return Success(response);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.StoreMemoryToolName, Title = "Store Project Vector Memory")]
    [Description("Store durable project knowledge or workspace notes. Approved project standards tagged development-standard appear in the startup bundle.")]
    public async Task<CallToolResult> StoreMemoryAsync(
        string sessionId,
        string content,
        string[]? tags = null,
        [Description("workspace (default) binds to this workspace; project shares with every workspace.")] string scope = "workspace",
        CancellationToken cancellationToken = default)
    {
        var (credential, sessionError) = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (sessionError is not null) return sessionError;

        var (response, error) = await _service.StoreMemoryAsync(
            credential!,
            sessionId,
            content,
            tags,
            cancellationToken,
            scope).ConfigureAwait(false);

        if (error is not null)
            return ProjectContextToolError.Create(error);

        return Success(response);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.SearchMemoryToolName, Title = "Search Project Vector Memories")]
    [Description("Search the project. Workspace filtering includes both the current workspace and project-shared memories.")]
    public async Task<CallToolResult> SearchMemoriesAsync(
        string sessionId,
        string query,
        int limit = 10,
        float minScore = 0.0f,
        bool restrictToWorkspace = false,
        CancellationToken cancellationToken = default)
    {
        var (credential, sessionError) = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (sessionError is not null) return sessionError;
        var (response, error) = await _service.SearchMemoriesAsync(
            credential!,
            sessionId,
            query,
            limit,
            minScore,
            restrictToWorkspace,
            cancellationToken).ConfigureAwait(false);

        if (error is not null)
            return ProjectContextToolError.Create(error);

        return Success(response);
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ForgetMemoryToolName, Title = "Forget Project Memory")]
    public async Task<CallToolResult> ForgetMemoryAsync(
        string sessionId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        var (credential, sessionError) = await ResolveSessionCredentialAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (sessionError is not null) return sessionError;

        var (response, error) = await _service.ForgetMemoryAsync(
            credential!,
            sessionId,
            memoryId,
            cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return ProjectContextToolError.Create(error);

        return Success(new { forgotten = response });
    }

}
