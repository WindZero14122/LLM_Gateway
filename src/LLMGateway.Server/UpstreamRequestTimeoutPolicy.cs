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
    internal const int SenseNovaMinimumSeconds = 300;
    // Compaction summarizes the full conversation and can outlast a normal turn.
    internal const int CompactionMinimumSeconds = 300;

    internal static int? ResolveSeconds(Provider provider, bool isCompactionTurn = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var configured = provider.TimeoutSeconds;
        var resolved = (provider.Kind, configured) switch
        {
            (ProviderKind.AntigravityOAuth, int seconds) => Math.Max(seconds, AntigravityMinimumSeconds),
            (ProviderKind.CodexOAuth, int seconds) => Math.Max(seconds, CodexMinimumSeconds),
            (ProviderKind.CommandCodeApiKey, int seconds) => Math.Max(seconds, CommandCodeMinimumSeconds),
            (_, int seconds) when CommandCodeProviderIdentity.IsCommandCode(provider) => Math.Max(seconds, CommandCodeMinimumSeconds),
            (_, int seconds) when SenseNovaProviderIdentity.IsSenseNova(provider) => Math.Max(seconds, SenseNovaMinimumSeconds),
            _ => configured
        };
        return isCompactionTurn && resolved is int resolvedSeconds
            ? Math.Max(resolvedSeconds, CompactionMinimumSeconds)
            : resolved;
    }

    internal static UpstreamTimeoutScope BeginScope(
        Provider provider,
        CancellationToken callerCancellationToken,
        bool isCompactionTurn = false,
        bool recordDiagnostic = false)
    {
        var timeoutSeconds = ResolveSeconds(provider, isCompactionTurn);
        if (recordDiagnostic)
        {
            Diagnostics.DiagnosticSession.Current?.Set("gateway.provider_timeout_seconds", timeoutSeconds);
        }

        if (timeoutSeconds is not int seconds)
        {
            return new UpstreamTimeoutScope(callerCancellationToken, null);
        }

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return new UpstreamTimeoutScope(timeoutCts.Token, timeoutCts);
    }
}

internal readonly struct UpstreamTimeoutScope(CancellationToken token, CancellationTokenSource? source) : IDisposable
{
    public CancellationToken Token { get; } = token;

    public bool IsTimedOut => source?.IsCancellationRequested == true;

    public void Dispose() => source?.Dispose();
}
