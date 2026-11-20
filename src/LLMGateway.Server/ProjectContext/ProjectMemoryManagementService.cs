using System.Text;
using LLMGateway.Core.ProjectContext;

namespace LLMGateway.Server.ProjectContext;

/// <summary>
/// Host-local project-memory administration. MCP callers continue to use
/// ProjectContextService with project credentials; the desktop UI uses this
/// service so it does not need to fabricate a session or credential.
/// </summary>
public sealed class ProjectMemoryManagementService(
    IProjectContextRepository repository,
    IProjectContextEmbedder embedder)
{
    private readonly IProjectContextRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly IProjectContextEmbedder _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));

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

        var project = await _repository.CreateProjectAsync(name.Trim(), cancellationToken: cancellationToken).ConfigureAwait(false);
        var workspace = await _repository.RegisterWorkspaceAsync(project.Id, machineId.Trim(), Path.GetFullPath(rootPath), cancellationToken).ConfigureAwait(false);
        var workstream = await _repository.CreateWorkstreamAsync(
            project.Id,
            "Main Development",
            $"Active focus for {name.Trim()}",
            "Development",
            new[] { "general" },
            new[] { "Focused verification complete", "Changes documented" },
            workspaceId: workspace.Id,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        project = await _repository.UpdateProjectAsync(
            project.Id,
            project.Revision,
            newName: null,
            newDefaultWorkstreamId: workstream.Id,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return (project, workstream, null);
    }

    private static ProjectContextError Invalid(string message) =>
        new(ProjectContextErrorCodes.InvalidArgument, message);
}
