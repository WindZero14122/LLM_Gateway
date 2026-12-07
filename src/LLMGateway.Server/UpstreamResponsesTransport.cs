using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Server.Compatibility;

namespace LLMGateway.Server;

/// <summary>
/// Shared upstream OpenAI Responses HTTP sender that applies provider-specific
/// request normalization and probes <c>/responses</c> with fallback to
/// <c>/v1/responses</c> only on conventional 404/405 route misses.
/// </summary>
internal static class UpstreamResponsesTransport
{
    public static bool RequiresRequestNormalization(Provider provider)
        => provider.Kind == ProviderKind.SenseNovaResponsesApiKey || CommandCodeProviderIdentity.IsCommandCode(provider);

    public static string NormalizeProviderRequest(Provider provider, string upstreamJson, string? upstreamModelId)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(upstreamJson);

        if (provider.Kind == ProviderKind.SenseNovaResponsesApiKey)
        {
            return SenseNovaResponsesRequestNormalizer.Normalize(upstreamJson);
        }

        if (CommandCodeProviderIdentity.IsCommandCode(provider))
        {
            return CommandCodeRequestPolicy.NormalizeResponsesRequest(upstreamJson, upstreamModelId);
        }

        return upstreamJson;
    }

    public static IReadOnlyList<Uri> GetCandidateEndpoints(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var primary = ProviderUpstreamRequestFactory.ResponsesEndpoint(provider);
        var trimmed = provider.BaseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
        {
            return [primary];
        }

        return [primary, new Uri(trimmed + "/v1/responses", UriKind.Absolute)];
    }

    public static async Task<UpstreamResponse> SendWithEndpointFallbackAsync(
        IUpstreamClient upstreamClient,
        Provider provider,
        string apiKey,
        string upstreamJson,
        bool isStreaming,
        IReadOnlyDictionary<string, string>? headers,
        UpstreamExecutionContext executionContext,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte>? utf8Body = null)
    {
        ArgumentNullException.ThrowIfNull(upstreamClient);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(executionContext);

        var candidates = GetCandidateEndpoints(provider);
        var collector = executionContext.AttemptCollector ?? new UpstreamAttemptCollector();
        var effectiveExecution = ReferenceEquals(executionContext.AttemptCollector, collector)
            ? executionContext
            : executionContext with { AttemptCollector = collector };
        var trackRateLimitAttempts = effectiveExecution.AllowCompactionRateLimitRetry || effectiveExecution.AllowInferenceRateLimitRetry;

        UpstreamResponse? upstreamResponse = null;
        for (var index = 0; index < candidates.Count; index++)
        {
            var request = new UpstreamRequest(
                candidates[index],
                apiKey,
                upstreamJson,
                isStreaming,
                headers,
                UpstreamAuthentication.Bearer,
                effectiveExecution,
                Utf8Body: utf8Body);

            upstreamResponse = await upstreamClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var isLastCandidate = index == candidates.Count - 1;
            if (upstreamResponse.IsSuccessStatusCode ||
                upstreamResponse.StatusCode is not (StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed) ||
                collector.Attempts.Any(static attempt => attempt.FailureReason == "provider_key_auth_rejected" && attempt.RetryScheduled) ||
                (trackRateLimitAttempts && collector.Attempts.Any(static attempt => attempt.StatusCode == StatusCodes.Status429TooManyRequests)) ||
                isLastCandidate)
            {
                return upstreamResponse;
            }

            await upstreamResponse.DisposeAsync().ConfigureAwait(false);
            upstreamResponse = null;
        }

        throw new InvalidOperationException("No Responses upstream endpoint was available.");
    }
}
