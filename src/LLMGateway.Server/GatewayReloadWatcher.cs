using LLMGateway.Infrastructure;

namespace LLMGateway.Server;

/// <summary>
/// Polls a local "reload requested" signal file written by the desktop app
/// after a configuration save, then reloads the runtime catalog without a
/// process restart. Only a boolean signal crosses the process boundary; no
/// secrets or configuration payloads are written to the signal file.
/// </summary>
public sealed class GatewayReloadWatcher(
    GatewayRuntimeConfiguration configuration,
    IDataDirectoryProvider dataDirectories,
    ILogger<GatewayReloadWatcher> logger) : IHostedService, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1500);

    private readonly GatewayRuntimeConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly string _signalPath = (dataDirectories ?? throw new ArgumentNullException(nameof(dataDirectories))).GetFilePath("reload.requested");
    private readonly ILogger<GatewayReloadWatcher> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private Timer? _timer;
    private int _reloading;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(OnTick, null, PollInterval, PollInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Dispose();
        return Task.CompletedTask;
    }

    private void OnTick(object? state)
    {
        // Timer callbacks may overlap when a reload takes longer than the
        // polling interval. Only the callback that successfully acquires the
        // gate may release it; a skipped callback must never clear the flag.
        if (Interlocked.CompareExchange(ref _reloading, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (!TryReadSignal(out var signalToken))
            {
                return;
            }

            _configuration.ReloadAsync(CancellationToken.None).GetAwaiter().GetResult();
            // A second save can happen while ReloadAsync is running. Keep the
            // newer marker for the next poll instead of deleting it blindly.
            TryDeleteSignalFile(signalToken);
            _logger.LogInformation("Reloaded gateway configuration after a local reload request.");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to reload gateway configuration from the local reload signal.");
        }
        finally
        {
            Volatile.Write(ref _reloading, 0);
        }
    }

    private bool TryReadSignal(out string signalToken)
    {
        signalToken = string.Empty;
        try
        {
            if (!File.Exists(_signalPath))
            {
                return false;
            }

            signalToken = File.ReadAllText(_signalPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Could not read the local reload signal file; it will be retried on the next poll.");
            return false;
        }
    }

    private void TryDeleteSignalFile(string expectedToken)
    {
        try
        {
            if (!File.Exists(_signalPath))
            {
                return;
            }

            // Compare the marker content before deleting. App writes a fresh
            // timestamp token for each save, so a changed value means another
            // reload request arrived while this one was in flight.
            if (!string.Equals(File.ReadAllText(_signalPath), expectedToken, StringComparison.Ordinal))
            {
                return;
            }

            File.Delete(_signalPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Could not remove the local reload signal file; it will be retried on the next poll.");
        }
    }

    public void Dispose() => _timer?.Dispose();
}
