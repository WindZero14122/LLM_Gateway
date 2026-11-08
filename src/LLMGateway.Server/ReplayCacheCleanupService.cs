using Microsoft.Extensions.Hosting;

namespace LLMGateway.Server;

/// <summary>Releases expired in-memory replay state while retaining request-time expiry checks.</summary>
public sealed class ReplayCacheCleanupService(
    ResponsesReplayStores responsesReplayStores,
    DeepSeekReasoningCache deepSeekReasoningCache,
    OAuth.AntigravityThoughtSignatureStore? thoughtSignatureStore = null) : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CleanupExpiredEntries();
        using var timer = new PeriodicTimer(CleanupInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                CleanupExpiredEntries();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void CleanupExpiredEntries()
    {
        responsesReplayStores.CleanupExpiredEntries();
        deepSeekReasoningCache.CleanupExpiredEntries();
        thoughtSignatureStore?.CleanupExpiredEntries();
    }
}
