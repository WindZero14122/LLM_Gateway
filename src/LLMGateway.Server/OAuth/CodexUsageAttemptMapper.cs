using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;

namespace LLMGateway.Server.OAuth;

public static class CodexUsageAttemptMapper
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

    internal static IReadOnlyList<UsageAttempt> ApplyObservedServiceTiers(
        IReadOnlyList<UsageAttempt> attempts, string? requested, string? reported)
        => requested is null && reported is null
            ? attempts
            : attempts.Select((attempt, index) => attempt with
            {
                RequestedServiceTier = UsageServiceTier.Normalize(requested),
                ReportedServiceTier = index == attempts.Count - 1 && attempt.IsWinner
                    ? UsageServiceTier.Normalize(reported)
                    : null
            }).ToArray();

    internal static IReadOnlyList<UsageAttempt> ApplyVerifiedAutoReviewLocalAccounting(
        ProviderKind providerKind,
        CodexExecutionCapture? capture,
        IReadOnlyList<UsageAttempt> attempts)
    {
        if (providerKind != ProviderKind.CodexOAuth ||
            capture is not { UpstreamRequestSent: true, HasAuthenticatedAutoReviewRoute: true })
        {
            return attempts;
        }

        return attempts.Select(static attempt =>
            CodexInternalModels.IsAutoReviewModel(attempt.UpstreamModelId) &&
            !string.IsNullOrWhiteSpace(attempt.OAuthAccountScopeKey)
                ? attempt with
                {
                    EstimatedCost = 0m,
                    PriceSnapshot = new UsagePriceSnapshot(0m, 0m, 0m, 0m, "CNY"),
                    CostSource = "gateway-codex-auto-review-zero"
                }
                : attempt).ToArray();
    }
}
