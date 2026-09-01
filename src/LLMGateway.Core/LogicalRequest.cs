using System.Collections.ObjectModel;

namespace LLMGateway.Core;

public sealed record ChatMessage
{
    public RequestMessageRole Role { get; }

    public string Content { get; }

    public string? Name { get; }

    public ChatMessage(RequestMessageRole role, string content, string? name = null)
    {
        Role = role;
        Content = content ?? throw new ArgumentNullException(nameof(content));
        Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }
}

/// <summary>
/// Provider-neutral request state. Provider wire formats and agentic behavior
/// are deliberately outside this type.
/// </summary>
public sealed record LogicalRequest
{
    public string Id { get; }

    public string RequestId => Id;

    public string PublicModelId { get; }

    public string Model => PublicModelId;

    public IReadOnlyList<ChatMessage> Messages { get; }

    public IReadOnlyList<ChatMessage> InputMessages => Messages;

    public CapabilityRequirements CapabilityRequirements { get; }

    public CapabilityRequirements RequiredCapabilities => CapabilityRequirements;

    public bool AllowUnknownCapabilities { get; }

    public ReasoningPolicy ReasoningPolicy { get; }

    public LogicalRequestStatus Status { get; }

    public RequestStatus RequestStatus => (RequestStatus)Status;

    public DateTimeOffset CreatedAt { get; }

    public string? CorrelationId { get; }

    public IReadOnlyDictionary<string, string> Metadata { get; }

    public bool IsTerminal => Status is LogicalRequestStatus.Succeeded
        or LogicalRequestStatus.Failed
        or LogicalRequestStatus.Cancelled
        or LogicalRequestStatus.Rejected;

    public LogicalRequest(
        string id,
        string publicModelId,
        IEnumerable<ChatMessage> messages,
        CapabilityRequirements? capabilityRequirements = null,
        ReasoningPolicy reasoningPolicy = ReasoningPolicy.Optional,
        bool allowUnknownCapabilities = false,
        string? correlationId = null,
        DateTimeOffset? createdAt = null,
        LogicalRequestStatus status = LogicalRequestStatus.Received,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        Id = DomainGuard.Required(id, nameof(id));
        PublicModelId = DomainGuard.Required(publicModelId, nameof(publicModelId));
        ArgumentNullException.ThrowIfNull(messages);
        var copiedMessages = messages.ToArray();
        if (copiedMessages.Any(static message => message is null))
        {
            throw new ArgumentException("Messages cannot contain null values.", nameof(messages));
        }

        Messages = Array.AsReadOnly(copiedMessages);
        CapabilityRequirements = capabilityRequirements ?? new CapabilityRequirements();
        AllowUnknownCapabilities = allowUnknownCapabilities;
        ReasoningPolicy = reasoningPolicy;
        Status = status;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        var metadataCopy = metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
        Metadata = new ReadOnlyDictionary<string, string>(metadataCopy);
    }

    public LogicalRequest MarkRouted() => WithStatus(LogicalRequestStatus.Routed);

    public LogicalRequest MarkInProgress() => WithStatus(LogicalRequestStatus.InProgress);

    public LogicalRequest MarkSucceeded() => WithStatus(LogicalRequestStatus.Succeeded);

    public LogicalRequest MarkFailed() => WithStatus(LogicalRequestStatus.Failed);

    public LogicalRequest MarkCancelled() => WithStatus(LogicalRequestStatus.Cancelled);

    public LogicalRequest MarkRejected() => WithStatus(LogicalRequestStatus.Rejected);

    public LogicalRequest WithStatus(LogicalRequestStatus status)
        => new(
            Id,
            PublicModelId,
            Messages,
            CapabilityRequirements,
            ReasoningPolicy,
            AllowUnknownCapabilities,
            CorrelationId,
            CreatedAt,
            status,
            Metadata);
}
