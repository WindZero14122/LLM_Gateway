using LLMGateway.Core;

namespace LLMGateway.Server;

internal static class UpstreamRequestTimeoutPolicy
{
    // The legacy batch-test dialog also persists the provider request timeout.
    // Its 10-second default is too short for OAuth thinking models.
    // Keep an explicitly unlimited timeout unlimited; bound configured shorter
    // values for this OAuth upstream so a normal inference is not cut off.
    internal const int AntigravityMinimumSeconds = 300;
    internal const int CodexMinimumSeconds = 300;
    internal const int CommandCodeMinimumSeconds = 300;

    internal static int? ResolveSeconds(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var configured = provider.TimeoutSeconds;
        return (provider.Kind, configured) switch
        {
            (ProviderKind.AntigravityOAuth, int seconds) => Math.Max(seconds, AntigravityMinimumSeconds),
            (ProviderKind.CodexOAuth, int seconds) => Math.Max(seconds, CodexMinimumSeconds),
            (_, int seconds) when IsCommandCode(provider) => Math.Max(seconds, CommandCodeMinimumSeconds),
            _ => configured
        };
    }

    private static bool IsCommandCode(Provider provider)
        => Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var endpoint) &&
           string.Equals(endpoint.Host, "api.commandcode.ai", StringComparison.OrdinalIgnoreCase);
}
