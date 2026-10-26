using LLMGateway.Core.Diagnostics;

namespace LLMGateway.Server.Diagnostics;

/// <summary>Retention stays active even when diagnostic collection is disabled.</summary>
public sealed class DiagnosticCleanupService(IDiagnosticStore store) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await store.CleanupAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var status = await store.GetStatusAsync(stoppingToken).ConfigureAwait(false);
                var delay = status.NextExpiryUtc is { } expiry
                    ? TimeSpan.FromMilliseconds(Math.Clamp((expiry - DateTimeOffset.UtcNow).TotalMilliseconds, 1, 60000))
                    : TimeSpan.FromMinutes(1);
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                await store.CleanupAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
