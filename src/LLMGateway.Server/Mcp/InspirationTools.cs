using System.Text.Json;
using LLMGateway.Core.Inspirations;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

/// <summary>Agent-facing create-only access to the same local inspiration library used by the sidebar.</summary>
[McpServerToolType]
public sealed class InspirationTools(IInspirationRepository repository)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    /// <summary>Save a useful thought or idea into the local Inspiration sidebar.</summary>
    /// <param name="body">The original idea text. It is saved as supplied and is never rewritten by an AI review.</param>
    /// <param name="title">Optional short title; the sidebar derives one from the first line when omitted.</param>
    /// <param name="priority">Optional user priority: P0, P1, P2, or P3.</param>
    [McpServerTool]
    public async Task<string> CreateInspirationAsync(
        string body,
        string? title = null,
        string? priority = null,
        CancellationToken cancellationToken = default)
    {
        InspirationPriority? parsedPriority = null;
        if (!string.IsNullOrWhiteSpace(priority))
        {
            if (!Enum.TryParse<InspirationPriority>(priority.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                throw new InvalidOperationException("invalid_inspiration_priority: use P0, P1, P2, or P3");
            parsedPriority = parsed;
        }

        var item = await repository.CreateAsync(
            InspirationWorkspace.Local,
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
