using LLMGateway.Infrastructure;

namespace LLMGateway.Server.Diagnostics;

/// <summary>Expires only known rolling file sinks, independently of capture being enabled.</summary>
public sealed class RollingLogCleanupService(IDataDirectoryProvider directories) : BackgroundService
{
    private static readonly string[] OwnedLogs =
    [
        "LLMGateway-server.log", "LLMGateway-app.log", "mcp-debug.log", "audit.ndjson", "request-bodies.log"
    ];

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await CleanupAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                await CleanupAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        foreach (var name in OwnedLogs)
        {
            try { await RollingFileLogger.CleanupAsync(directories, name, cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Auxiliary cleanup failures must not block gateway startup.
            }
        }
    }
}
