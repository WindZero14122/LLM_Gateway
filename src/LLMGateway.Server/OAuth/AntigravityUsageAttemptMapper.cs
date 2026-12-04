using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;

namespace LLMGateway.Server.OAuth;

public static class AntigravityUsageAttemptMapper
{
    public static IReadOnlyList<UsageAttempt> Map(
        string providerId,
        string providerModelId,
        string upstreamModelId,
        int finalStatusCode,
        bool wasCancelled,
        UsageTokens tokens,
        long? timeToFirstMeaningfulOutputMilliseconds,
        long durationMilliseconds,
        ProviderModelPricing? pricing,
        IReadOnlyList<UpstreamTransportAttempt> transportAttempts,
        string? failureReason = null,
        string? oauthAccountScopeKey = null)
        => UsageAttemptMapper.Map(
            providerId,
            providerModelId,
            upstreamModelId,
            finalStatusCode,
            wasCancelled,
            tokens,
            timeToFirstMeaningfulOutputMilliseconds,
            durationMilliseconds,
            pricing,
            transportAttempts,
            failureReason,
            oauthAccountScopeKey);
}
