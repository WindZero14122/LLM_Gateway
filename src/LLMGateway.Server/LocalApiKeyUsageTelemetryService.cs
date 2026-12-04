using Microsoft.Data.Sqlite;
using System.Threading.Channels;

namespace LLMGateway.Server;

internal enum LocalApiKeyUsageWriteResult
{
    Recorded,
    KeyMissing,
    Failed
}

/// <summary>Persists Local API Key usage telemetry away from the authentication path.</summary>
public sealed class LocalApiKeyUsageTelemetryService : BackgroundService
{
    internal LocalApiKeyUsageTelemetryService(
        Func<string, DateTime, CancellationToken, Task<bool>> recordUsageAsync,
        ILogger<LocalApiKeyUsageTelemetryService> logger)
    {
        _recordUsageAsync = recordUsageAsync ?? throw new ArgumentNullException(nameof(recordUsageAsync));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public LocalApiKeyUsageTelemetryService(
        GatewayRuntimeConfiguration configuration,
        ILogger<LocalApiKeyUsageTelemetryService> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _recordUsageAsync = configuration.RecordLocalApiKeyUseAsync;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private const int MaxAttempts = 3;
    private readonly Func<string, DateTime, CancellationToken, Task<bool>> _recordUsageAsync;
    private readonly ILogger<LocalApiKeyUsageTelemetryService> _logger;
    private readonly Channel<UsageUpdate> _updates = Channel.CreateBounded<UsageUpdate>(new BoundedChannelOptions(128)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });

    internal bool TryQueue(string keyId, DateTime usedAtUtc, Action<LocalApiKeyUsageWriteResult> completed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentNullException.ThrowIfNull(completed);
        if (_updates.Writer.TryWrite(new UsageUpdate(keyId, usedAtUtc, completed)))
        {
            return true;
        }

        _logger.LogWarning("Local API Key usage telemetry queue is full; the update could not be queued.");
        return false;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _updates.Writer.TryComplete();
        var executeTask = ExecuteTask;
        if (executeTask is not null)
        {
            try
            {
                await executeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var update in _updates.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await PersistAsync(update, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task PersistAsync(UsageUpdate update, CancellationToken stoppingToken)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                var rowExists = await _recordUsageAsync(update.KeyId, update.UsedAtUtc, stoppingToken)
                    .ConfigureAwait(false);
                update.Completed(rowExists ? LocalApiKeyUsageWriteResult.Recorded : LocalApiKeyUsageWriteResult.KeyMissing);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (attempt < MaxAttempts && IsTransient(exception))
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), stoppingToken).ConfigureAwait(false);
                    continue;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    "Could not persist Local API Key usage telemetry on attempt {AttemptCount} (error type {ExceptionType}).",
                    attempt,
                    exception.GetType().Name);
                update.Completed(LocalApiKeyUsageWriteResult.Failed);
                return;
            }
        }
    }

    private static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException || current is SqliteException { SqliteErrorCode: 5 or 6 or 10 })
            {
                return true;
            }
        }

        return false;
    }

    private sealed record UsageUpdate(
        string KeyId,
        DateTime UsedAtUtc,
        Action<LocalApiKeyUsageWriteResult> Completed);
}
