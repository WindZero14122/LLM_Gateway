using LLMGateway.Core;

namespace LLMGateway.Server;

internal static class UpstreamRequestTimeoutPolicy
{
    // The legacy batch-test dialog also persists the provider request timeout.
    // Its 10-second default is too short for Antigravity's thinking models.
    // Keep an explicitly unlimited timeout unlimited; bound configured shorter
    // values for this OAuth upstream so a normal inference is not cut off.
    internal const int AntigravityMinimumSeconds = 300;

    internal static int? ResolveSeconds(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var configured = provider.TimeoutSeconds;
        return provider.Kind == ProviderKind.AntigravityOAuth && configured is int seconds
            ? Math.Max(seconds, AntigravityMinimumSeconds)
            : configured;
    }
}
