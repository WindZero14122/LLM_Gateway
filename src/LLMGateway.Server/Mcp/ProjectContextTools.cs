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
    ProjectCatalogSynchronizer? catalogSynchronizer = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly ProjectContext.ProjectContextService _service = service ?? throw new ArgumentNullException(nameof(service));
    private readonly ProjectCatalogSynchronizer? _catalogSynchronizer = catalogSynchronizer;

    [McpServerTool(Name = ProjectContextMcpConstants.OpenToolName, Title = "Open Project Context")]
    [Description("Call first with the registered workspacePath or workspaceId. The project credential does not pick a workspace. Returns core standards, current objective, latest checkpoint and handoff workflow.")]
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
        CancellationToken cancellationToken = default)
    {
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");
        if (string.IsNullOrWhiteSpace(workspaceId) && string.IsNullOrWhiteSpace(workspacePath))
            workspaceId = ProjectContextMcpAccessFilter.CurrentWorkspaceId;

        var syncWarning = await TrySynchronizeWorkspaceAsync(
            workspacePath,
            credential.ProjectId,
            cancellationToken).ConfigureAwait(false);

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
        {
            var details = syncWarning is null
                ? error.Details
                : new { error.Details, workspaceSyncWarning = syncWarning };
            throw new InvalidOperationException(ProjectContextToolError.Format(error with { Details = details }, credential.ProjectId));
        }

        return JsonSerializer.Serialize(response, JsonOptions);
    }

    private async Task<string?> TrySynchronizeWorkspaceAsync(
        string? workspacePath,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (_catalogSynchronizer is null || string.IsNullOrWhiteSpace(workspacePath))
            return null;

        try
        {
            if (!Path.IsPathFullyQualified(workspacePath))
                return "workspacePath must be absolute; the workspace was not synchronized.";
            var sync = await _catalogSynchronizer.SynchronizeWorkspacePathAsync(
                Environment.MachineName,
                workspacePath,
                projectId,
                cancellationToken).ConfigureAwait(false);
            return sync.Warnings is { Count: > 0 }
                ? string.Join(" ", sync.Warnings)
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return "Workspace synchronization did not complete: " + exception.Message;
        }
    }

    [McpServerTool(Name = ProjectContextMcpConstants.ReadDocumentToolName, Title = "Read Project Document")]
    public async Task<string> ReadDocumentAsync(
        string sessionId,
        string documentId,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");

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
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");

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
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");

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
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");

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
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");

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
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");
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
        var credential = ProjectContextMcpAccessFilter.CurrentCredential
            ?? throw new InvalidOperationException("Project context authentication required.");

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
