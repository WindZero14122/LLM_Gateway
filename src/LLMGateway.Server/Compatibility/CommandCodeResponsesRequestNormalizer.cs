using LLMGateway.Core;
using LLMGateway.Providers;

namespace LLMGateway.Server.Compatibility;

/// <summary>
/// Adapts Codex's native Responses request to the subset Command Code accepts.
/// Delegates to the shared CommandCodeRequestPolicy and CommandCodeProviderIdentity.
/// </summary>
internal static class CommandCodeResponsesRequestNormalizer
{
    internal static bool AppliesTo(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return CommandCodeProviderIdentity.IsCommandCode(provider);
    }

    internal static string Normalize(string rawJson, string? upstreamModelId = null)
        => CommandCodeRequestPolicy.NormalizeResponsesRequest(rawJson, upstreamModelId);
}