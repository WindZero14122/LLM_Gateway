using LLMGateway.Core.Usage;
using LLMGateway.Providers;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// A request-local container to capture intermediate execution metrics and status from Codex OAuth.
/// </summary>
public sealed class CodexExecutionCapture : IOAuthExecutionCapture
{
    internal long RequestBodyLimitBytes { get; init; } = ResponsesRequestBodyBudget.CodexLimitBytes;
    internal CodexReplayAccountBinding? ReplayAccountBinding { get; init; }
    internal bool IsAutoReviewRequest { get; init; }
    internal bool HasAuthenticatedAutoReviewRoute { get; init; }
    internal bool PreserveNativeWirePayload { get; init; }
    internal string? NativeClientVersion { get; init; }
    public string? RawRequestJson { get; internal set; }
    public UsageTokens Tokens { get; internal set; } = UsageTokens.Unknown;
    public long? TimeToFirstMeaningfulOutputMilliseconds { get; internal set; }
    internal string? RequestedServiceTier { get; set; }
    public string? OAuthAccountScopeKey { get; internal set; }
    /// <summary>
    /// Null means the caller did not provide send evidence (compatibility path),
    /// false means the request was rejected before sending, true means the
    /// request reached the upstream send call.
    /// </summary>
    public bool? UpstreamRequestSent { get; internal set; }
    public bool ProtocolFailed { get; internal set; }
    public UpstreamAttemptCollector Attempts { get; } = new();
    public string? FailureReason { get; internal set; }

    internal void UpdateTokens(UsageTokens latest)
        => Tokens = Tokens.MergeWith(latest);

    internal void UpdateTimeToFirstMeaningfulOutput(long elapsedMilliseconds)
        => TimeToFirstMeaningfulOutputMilliseconds ??= elapsedMilliseconds;
}
