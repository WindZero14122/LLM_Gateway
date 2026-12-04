using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server;

/// <summary>
/// Applies persisted SQLite configuration revisions. The database revision is never consumed
/// or deleted; each running host independently acknowledges only a completed runtime load.
/// </summary>
public sealed class GatewayReloadWatcher : BackgroundService
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(1500);

    private readonly Func<Func<CancellationToken, Task>, CancellationToken, Task> _initialize;
    private readonly Func<CancellationToken, Task<long>> _readSavedRevision;
    private readonly Func<CancellationToken, Task> _reload;
    private readonly ILogger<GatewayReloadWatcher> _logger;
    private readonly TimeSpan _pollInterval;
    private long _appliedRevision = -1;

    public GatewayReloadWatcher(
        GatewayRuntimeConfiguration configuration,
        GatewayConfigurationRevisionStore revisions,
        ILogger<GatewayReloadWatcher> logger)
        : this(configuration.InitializeAsync, revisions.ReadSavedRevisionAsync, configuration.ReloadAsync,
            logger, DefaultPollInterval)
    {
    }

    internal GatewayReloadWatcher(
        Func<Func<CancellationToken, Task>, CancellationToken, Task> initialize,
        Func<CancellationToken, Task<long>> readSavedRevision,
        Func<CancellationToken, Task> reload,
        ILogger<GatewayReloadWatcher> logger,
        TimeSpan pollInterval)
    {
        _initialize = initialize ?? throw new ArgumentNullException(nameof(initialize));
        _readSavedRevision = readSavedRevision ?? throw new ArgumentNullException(nameof(readSavedRevision));
        _reload = reload ?? throw new ArgumentNullException(nameof(reload));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (pollInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pollInterval));
        _pollInterval = pollInterval;
    }

    public long AppliedRevision => Interlocked.Read(ref _appliedRevision);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Keep the initial load on the host's startup path. Storage migration and import
        // finish first, then capture the revision *before* reading the runtime snapshot.
        await _initialize(ApplyInitialRevisionAsync, cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ApplyPendingRevisionAsync(stoppingToken).ConfigureAwait(false))
                {
                    // A commit during the reload was not acknowledged. Look again now
                    // rather than waiting a full interval for the next observation.
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning("Gateway configuration reload will be retried ({ExceptionType}).",
                    exception.GetType().Name);
            }

            try
            {
                await Task.Delay(_pollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task ApplyInitialRevisionAsync(CancellationToken cancellationToken)
        => await ApplyPendingRevisionAsync(cancellationToken).ConfigureAwait(false);

    private async Task<bool> ApplyPendingRevisionAsync(CancellationToken cancellationToken)
    {
        var targetRevision = await _readSavedRevision(cancellationToken).ConfigureAwait(false);
        if (targetRevision <= AppliedRevision) return false;

        await _reload(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _appliedRevision, targetRevision);
        _logger.LogInformation("Applied gateway configuration revision {Revision}.", targetRevision);
        return true;
    }
}
