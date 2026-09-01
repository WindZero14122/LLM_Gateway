namespace LLMGateway.Core;

/// <summary>One transparent call made to a concrete provider model.</summary>
public sealed record UpstreamAttempt
{
    public string Id { get; }

    public string AttemptId => Id;

    public string LogicalRequestId { get; }

    public string ProviderModelId { get; }

    public int AttemptNumber { get; }

    public UpstreamAttemptStatus Status { get; }

    public AttemptStatus AttemptStatus => (AttemptStatus)Status;

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset? StartedAt { get; }

    public DateTimeOffset? CompletedAt { get; }

    public string? Output { get; }

    public string? ResponseText => Output;

    public string? Error { get; }

    public bool HasMeaningfulOutput => !string.IsNullOrWhiteSpace(Output);

    public bool IsTerminal => Status is UpstreamAttemptStatus.Succeeded
        or UpstreamAttemptStatus.Failed
        or UpstreamAttemptStatus.TimedOut
        or UpstreamAttemptStatus.Cancelled
        or UpstreamAttemptStatus.Rejected;

    public UpstreamAttempt(
        string id,
        string logicalRequestId,
        string providerModelId,
        int attemptNumber = 1,
        UpstreamAttemptStatus status = UpstreamAttemptStatus.Pending,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? completedAt = null,
        string? output = null,
        string? error = null)
    {
        Id = DomainGuard.Required(id, nameof(id));
        LogicalRequestId = DomainGuard.Required(logicalRequestId, nameof(logicalRequestId));
        ProviderModelId = DomainGuard.Required(providerModelId, nameof(providerModelId));
        if (attemptNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptNumber), "Attempt numbers start at one.");
        }

        AttemptNumber = attemptNumber;
        Status = status;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        StartedAt = startedAt;
        CompletedAt = completedAt;
        Output = output;
        Error = string.IsNullOrWhiteSpace(error) ? null : error.Trim();
    }

    public UpstreamAttempt Start(DateTimeOffset? at = null)
        => Copy(UpstreamAttemptStatus.Started, at ?? DateTimeOffset.UtcNow, null, Output, Error);

    public UpstreamAttempt Succeed(string output, DateTimeOffset? at = null)
        => Copy(UpstreamAttemptStatus.Succeeded, StartedAt ?? CreatedAt, at ?? DateTimeOffset.UtcNow, output, null);

    public UpstreamAttempt Fail(string error, DateTimeOffset? at = null)
        => Copy(UpstreamAttemptStatus.Failed, StartedAt ?? CreatedAt, at ?? DateTimeOffset.UtcNow, Output, error);

    public UpstreamAttempt TimeOut(string? error = null, DateTimeOffset? at = null)
        => Copy(UpstreamAttemptStatus.TimedOut, StartedAt ?? CreatedAt, at ?? DateTimeOffset.UtcNow, Output, error);

    public UpstreamAttempt Cancel(DateTimeOffset? at = null)
        => Copy(UpstreamAttemptStatus.Cancelled, StartedAt ?? CreatedAt, at ?? DateTimeOffset.UtcNow, Output, Error);

    public UpstreamAttempt Reject(string error, DateTimeOffset? at = null)
        => Copy(UpstreamAttemptStatus.Rejected, StartedAt ?? CreatedAt, at ?? DateTimeOffset.UtcNow, Output, error);

    private UpstreamAttempt Copy(
        UpstreamAttemptStatus status,
        DateTimeOffset? startedAt,
        DateTimeOffset? completedAt,
        string? output,
        string? error)
        => new(
            Id,
            LogicalRequestId,
            ProviderModelId,
            AttemptNumber,
            status,
            CreatedAt,
            startedAt,
            completedAt,
            output,
            error);
}
