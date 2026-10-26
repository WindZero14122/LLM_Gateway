namespace LLMGateway.Core.Diagnostics;

/// <summary>Only allow-listed metadata belongs here. Never include bodies, credentials or opaque state.</summary>
public sealed record DiagnosticAttempt(
    string AttemptId, string? ProviderId, string? ProviderModelId, string? UpstreamModelId,
    int? StatusCode, long? DurationMilliseconds, string? FailureReason,
    IReadOnlyDictionary<string, string> Configuration);

public sealed record DiagnosticRecord(
    string TraceId, string RequestId, DateTimeOffset StartedAtUtc, DateTimeOffset RecordedAtUtc,
    string GatewayVersion, string Method, string Path, int StatusCode, string FailureStage,
    string? ErrorCode, string? ErrorSummary, IReadOnlyDictionary<string, string> Configuration,
    IReadOnlyList<DiagnosticAttempt> Attempts, bool Truncated = false);

public sealed record DiagnosticWriteResult(bool Saved, string? FailureCode = null);
public sealed record DiagnosticStoreStatus(long Bytes, int Count, string? LastError = null, DateTimeOffset? NextExpiryUtc = null);

public interface IDiagnosticStore
{
    Task<DiagnosticWriteResult> SaveAsync(DiagnosticRecord record, CancellationToken cancellationToken = default);
    Task<DiagnosticRecord?> FindAsync(string traceId, CancellationToken cancellationToken = default);
    Task<DiagnosticStoreStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task CleanupAsync(CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}
