using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;

namespace LLMGateway.Server;

/// <summary>
/// Maps captured upstream transport attempts and final execution outcomes to
/// immutable ledger <see cref="UsageAttempt"/> records.
/// </summary>
internal static class UsageAttemptMapper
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
            return
            [
                CreateAttempt(
                    providerId,
                    providerModelId,
                    upstreamModelId,
                    finalStatusCode,
                    !wasCancelled && IsSuccess(finalStatusCode),
                    wasCancelled,
                    tokens,
                    timeToFirstMeaningfulOutputMilliseconds,
                    durationMilliseconds,
                    pricing,
                    failureReason,
                    oauthAccountScopeKey,
                    providerCredentialId: null)
            ];
        }

        var priorDurationMs = 0L;
        for (var i = 0; i < transportAttempts.Count - 1; i++)
        {
            priorDurationMs += Math.Max(0L, transportAttempts[i].DurationMs);
        }

        var attempts = new UsageAttempt[transportAttempts.Count];
        for (var index = 0; index < transportAttempts.Count; index++)
        {
            var source = transportAttempts[index];
            var isFinal = index == transportAttempts.Count - 1;
            var statusCode = isFinal
                ? finalStatusCode
                : source.StatusCode == 0
                    ? StatusCodes.Status502BadGateway
                    : source.StatusCode;
            var attemptTokens = isFinal ? tokens : UsageTokens.Unknown;
            var attemptTtft = isFinal ? timeToFirstMeaningfulOutputMilliseconds : null;
            // Transport attempts stop at ResponseHeadersRead; the final attempt owns end-to-end streaming time.
            var attemptDuration = isFinal
                ? Math.Max(source.DurationMs, Math.Max(0L, durationMilliseconds - priorDurationMs))
                : source.DurationMs;
            var attemptFailure = isFinal ? failureReason ?? source.FailureReason : source.FailureReason;
            attempts[index] = CreateAttempt(
                providerId,
                providerModelId,
                upstreamModelId,
                statusCode,
                isFinal && !wasCancelled && IsSuccess(finalStatusCode),
                wasCancelled && isFinal,
                attemptTokens,
                attemptTtft,
                attemptDuration,
                pricing,
                attemptFailure,
                source.OAuthAccountScopeKey ?? oauthAccountScopeKey,
                source.ProviderCredentialId);
        }

        return attempts;
    }

    public static UsageAttempt CreateSingle(
        string providerId,
        string providerModelId,
        string upstreamModelId,
        int statusCode,
        bool isWinner,
        bool wasCancelled,
        UsageTokens tokens,
        long? timeToFirstMeaningfulOutputMilliseconds,
        long durationMilliseconds,
        ProviderModelPricing? pricing,
        string? failureReason = null,
        string? oauthAccountScopeKey = null,
        string? providerCredentialId = null)
        => CreateAttempt(
            providerId,
            providerModelId,
            upstreamModelId,
            statusCode,
            isWinner,
            wasCancelled,
            tokens,
            timeToFirstMeaningfulOutputMilliseconds,
            durationMilliseconds,
            pricing,
            failureReason,
            oauthAccountScopeKey,
            providerCredentialId);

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
        return new UsageAttempt(
            providerId,
            providerModelId,
            upstreamModelId,
            statusCode,
            isWinner,
            wasCancelled,
            tokens,
            ttft,
            durationMilliseconds,
            cost?.CalculatedCost,
            UsagePriceSnapshot.FromPricing(pricing),
            cost?.CostSource,
            FailureReason: failureReason,
            OAuthAccountScopeKey: oauthAccountScopeKey,
            ProviderCredentialId: providerCredentialId);
    }

    private static bool IsSuccess(int statusCode) => statusCode is >= 200 and < 300;
}
