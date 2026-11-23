namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// Stable identity link between a sidebar project and its project-context record.
/// The row remains as a tombstone after a sidebar project is deleted so a later
/// reconciliation cannot import the same project again.
/// </summary>
public sealed class InspirationProjectContextLinkRow
{
    public string InspirationProjectId { get; set; } = string.Empty;
    public string ContextProjectId { get; set; } = string.Empty;
    /// <summary>The workspace currently represented by the sidebar folder binding.</summary>
    public string? ContextWorkspaceId { get; set; }
    public bool IsSourceDeleted { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
