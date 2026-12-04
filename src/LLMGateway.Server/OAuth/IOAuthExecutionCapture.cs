using LLMGateway.Core.Usage;
using LLMGateway.Providers;

namespace LLMGateway.Server.OAuth;

internal interface IOAuthExecutionCapture
{
    UsageTokens Tokens { get; }
    long? TimeToFirstMeaningfulOutputMilliseconds { get; }
    string? OAuthAccountScopeKey { get; }
    bool ProtocolFailed { get; }
    UpstreamAttemptCollector Attempts { get; }
    string? FailureReason { get; }
}
