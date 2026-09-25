using System.Text.Json;
using LLMGateway.Core.Inspirations;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

/// <summary>Agent-facing create-only access to the same local inspiration library used by the sidebar.</summary>
[McpServerToolType]
public sealed class InspirationTools(
    IInspirationRepository repository,
    IInspirationProjectRepository? projectRepository = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    /// <summary>List registered inspiration projects that can be targeted when creating an idea.</summary>
    [McpServerTool]
    public async Task<string> ListInspirationProjectsAsync(CancellationToken cancellationToken = default)
    {
        var projects = projectRepository is null
            ? Array.Empty<InspirationProject>()
            : await projectRepository.ListAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(projects.Select(static project => new
        {
            id = project.Id,
            name = project.Name
        }), JsonOptions);
    }

    /// <summary>Save a useful thought or idea into the local Inspiration sidebar.</summary>
    /// <param name="body">The original idea text. It is saved as supplied and is never rewritten by an AI review.</param>
    /// <param name="title">Optional short title; the sidebar derives one from the first line when omitted.</param>
    /// <param name="priority">Optional user priority: P0, P1, P2, or P3.</param>
    /// <param name="projectId">Optional project ID from list_inspiration_projects; omitted ideas are saved to the unbound workspace.</param>
    [McpServerTool]
    public async Task<string> CreateInspirationAsync(
        string body,
        string? title = null,
        string? priority = null,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        InspirationPriority? parsedPriority = null;
        if (!string.IsNullOrWhiteSpace(priority))
        {
            if (!Enum.TryParse<InspirationPriority>(priority.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                throw new InvalidOperationException("invalid_inspiration_priority: use P0, P1, P2, or P3");
            parsedPriority = parsed;
        }

        var workspaceId = InspirationWorkspace.Local;
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            if (projectRepository is null)
                throw new InvalidOperationException("inspiration_projects_unavailable: project binding is not initialized");
            var project = (await projectRepository.ListAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(candidate => string.Equals(candidate.Id, projectId.Trim(), StringComparison.Ordinal));
            if (project is null)
                throw new InvalidOperationException("unknown_inspiration_project: list projects and use a registered project ID");
            workspaceId = InspirationWorkspace.ForProject(project.Id);
        }

        var item = await repository.CreateAsync(
            workspaceId,
            title,
            body,
            parsedPriority,
            source: "agent",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            id = item.Id,
            title = item.DisplayTitle,
            priority = item.Priority?.ToString(),
            createdAtUtc = item.CreatedAtUtc,
            archiveStatus = "active"
        }, JsonOptions);
    }
}
