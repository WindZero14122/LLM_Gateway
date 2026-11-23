using LLMGateway.Core.Usage;

namespace LLMGateway.Server.Acp;

/// <summary>Request-local ACP outcome, including cancellation before the adapter can return a result.</summary>
public sealed class AcpExecutionCapture
{
    public bool PromptSent { get; internal set; }
    public string? FailureCode { get; internal set; }
    public UsageTokens Tokens { get; internal set; } = UsageTokens.Unknown;
    public long? TimeToFirstMeaningfulOutputMilliseconds { get; internal set; }
    public bool Completed { get; internal set; }
}
