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
    {
        ArgumentNullException.ThrowIfNull(transportAttempts);
        if (transportAttempts.Count == 0)
        {
            return [CreateAttempt(
                providerId, providerModelId, upstreamModelId, finalStatusCode, !wasCancelled && IsSuccess(finalStatusCode),
                wasCancelled, tokens, timeToFirstMeaningfulOutputMilliseconds, durationMilliseconds, pricing,
                failureReason, oauthAccountScopeKey, providerCredentialId: null)];
        }

        var attempts = new UsageAttempt[transportAttempts.Count];
        for (var index = 0; index < transportAttempts.Count; index++)
        {
            var source = transportAttempts[index];
            var isFinal = index == transportAttempts.Count - 1;
            var statusCode = isFinal ? finalStatusCode : source.StatusCode == 0 ? Microsoft.AspNetCore.Http.StatusCodes.Status502BadGateway : source.StatusCode;
            var attemptTokens = isFinal ? tokens : UsageTokens.Unknown;
            var attemptTtft = isFinal ? timeToFirstMeaningfulOutputMilliseconds : null;
            var attemptFailure = isFinal ? failureReason ?? source.FailureReason : source.FailureReason;
            attempts[index] = CreateAttempt(
                providerId, providerModelId, upstreamModelId, statusCode,
                isFinal && !wasCancelled && IsSuccess(finalStatusCode), wasCancelled && isFinal,
                attemptTokens, attemptTtft, source.DurationMs, pricing, attemptFailure,
                source.OAuthAccountScopeKey ?? oauthAccountScopeKey, source.ProviderCredentialId);
        }

        return attempts;
    }

    private static UsageAttempt CreateAttempt(
        string providerId,
        string providerModelId,
        string upstreamModelId,
        int statusCode,
        bool isWinner,
        bool wasCancelled,
        UsageTokens tokens,
        long? ttft,
        long durationMilliseconds,
        ProviderModelPricing? pricing,
        string? failureReason,
        string? oauthAccountScopeKey,
        string? providerCredentialId)
    {
        var cost = CostCalculator.Calculate(tokens, pricing);
        var priceSnapshot = pricing is null
            ? null
            : new UsagePriceSnapshot(
                pricing.InputPerMillionTokens,
                pricing.CachedReadPerMillionTokens,
                pricing.CacheWritePerMillionTokens,
                pricing.OutputPerMillionTokens,
                pricing.Currency);
        return new UsageAttempt(
            providerId, providerModelId, upstreamModelId, statusCode, isWinner, wasCancelled, tokens, ttft,
            durationMilliseconds, cost?.CalculatedCost, priceSnapshot, cost?.CostSource,
            FailureReason: failureReason, OAuthAccountScopeKey: oauthAccountScopeKey,
            ProviderCredentialId: providerCredentialId);
    }

    private static bool IsSuccess(int statusCode) => statusCode is >= 200 and < 300;
}
