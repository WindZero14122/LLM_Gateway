using System.Diagnostics;
using System.Collections.Concurrent;
using LLMGateway.Core.Search;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Search;

namespace LLMGateway.Server.Search;

/// <summary>
/// 统一搜索调度与执行中枢服务。
/// </summary>
public sealed class SearchExecutionService(
    SearchQuotaManager quotaManager,
    IHttpClientFactory httpClientFactory,
    ILogger<SearchExecutionService> logger,
    ISearchUsageStore? searchUsageStore = null,
    IStoredGatewayConfigurationRepository? configurationRepository = null,
    GatewayRuntimeSnapshotStore? runtimeSnapshots = null,
    ISearchProviderCredentialDispatchValidator? credentialDispatchValidator = null,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, Task> _backgroundAccounting = new();
    private long _nextAccountingId;
    private readonly object _syncLock = new();
    private const int PendingRaceUsageLimit = 64;
    private static readonly TimeSpan UsageWriteTimeout = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _raceUsageSlots = new(PendingRaceUsageLimit, PendingRaceUsageLimit);
    private readonly SemaphoreSlim _raceUsageWriter = new(1, 1);
    private readonly CancellationTokenSource _raceUsageShutdown = new();
    private readonly SemaphoreSlim _quotaPersistenceLock = new(1, 1);
    private List<SearchProviderConfig> _providers = [];
    private readonly Dictionary<string, string?> _apiKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISearchUsageStore? _searchUsageStore = searchUsageStore;
    private readonly IStoredGatewayConfigurationRepository? _configurationRepository = configurationRepository;
    private readonly GatewayRuntimeSnapshotStore? _runtimeSnapshots = runtimeSnapshots;
    private readonly ISearchProviderCredentialDispatchValidator? _credentialDispatchValidator = credentialDispatchValidator;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SearchQuotaManager _quotaManager = quotaManager ?? throw new ArgumentNullException(nameof(quotaManager));
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    private readonly ILogger<SearchExecutionService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private SearchRoutingStrategy _strategy = SearchRoutingStrategy.PriorityFailover;

    /// <summary>更新当前配置快照。</summary>
    public void UpdateConfiguration(
        IEnumerable<SearchProviderConfig> providers,
        IDictionary<string, string?> apiKeys,
        SearchRoutingStrategy strategy)
    {
        lock (_syncLock)
        {
            _providers = providers.ToList();
            _apiKeys.Clear();
            foreach (var (key, value) in apiKeys)
            {
                _apiKeys[key] = value;
            }

            _strategy = strategy;
        }
    }

    public async Task<SearchResponse> ExecuteSearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default,
        SearchRequestChannel channel = SearchRequestChannel.Http)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Query);
        var startedAtUtc = _timeProvider.GetUtcNow();
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var (response, deferUsage) = await ExecuteSearchCoreAsync(query, cancellationToken).ConfigureAwait(false);
            var record = new SearchRequestRecord(
                startedAtUtc,
                channel,
                response.UpstreamProviderId ?? string.Empty,
                response.UpstreamProviderName ?? string.Empty,
                response.Results.Count == 0 ? SearchRequestStatus.EmptyResults : SearchRequestStatus.Succeeded,
                stopwatch.ElapsedMilliseconds,
                response.Results.Count);
            if (deferUsage)
                TrackBackgroundAccounting(Task.Run(() => RecordRaceUsageAsync(record)));
            else
                await TryRecordAsync(record).ConfigureAwait(false);
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await TryRecordAsync(new SearchRequestRecord(
                startedAtUtc,
                channel,
                string.Empty,
                "失败/未知",
                SearchRequestStatus.Failed,
                stopwatch.ElapsedMilliseconds,
                0)).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(SearchResponse Response, bool DeferUsage)> ExecuteSearchCoreAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        List<SearchProviderConfig> currentProviders;
        Dictionary<string, string?> currentApiKeys;
        SearchRoutingStrategy currentStrategy;

        if (_runtimeSnapshots is { } snapshots)
        {
            var snapshot = snapshots.Current;
            currentProviders = [.. snapshot.SearchProviders];
            currentApiKeys = new Dictionary<string, string?>(snapshot.SearchApiKeys, StringComparer.OrdinalIgnoreCase);
            currentStrategy = snapshot.SearchStrategy;
        }
        else
        {
            lock (_syncLock)
            {
                currentProviders = [.. _providers];
                currentApiKeys = new Dictionary<string, string?>(_apiKeys, StringComparer.OrdinalIgnoreCase);
                currentStrategy = _strategy;
            }
        }

        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var usages = _quotaManager.GetAllUsages(today);
        var candidates = SearchRouter.SelectCandidates(currentProviders, usages, currentStrategy, today, now);
        if (query.MaxProviderAttempts is int maxAttempts)
        {
            candidates = candidates.Take(Math.Clamp(maxAttempts, 1, 50)).ToArray();
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("no_search_providers_available");
        }

        if (currentStrategy != SearchRoutingStrategy.RaceSpeed)
            return (await ExecuteSequentialAsync(query, candidates, currentApiKeys, cancellationToken).ConfigureAwait(false), false);

        // Reserve before dispatch so a completed search never waits on a full accounting queue.
        // Saturation applies backpressure before the upstream quota is spent.
        var deferUsage = _searchUsageStore is not null;
        if (deferUsage)
            await _raceUsageSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await ExecuteRaceAsync(query, candidates, currentApiKeys, cancellationToken).ConfigureAwait(false), deferUsage);
        }
        catch
        {
            if (deferUsage)
                _raceUsageSlots.Release();
            throw;
        }
    }

    private async Task ValidateSearchCredentialAsync(
        SearchProviderConfig provider,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        if (_credentialDispatchValidator is null) return;
        var invalidCode = await _credentialDispatchValidator.ValidateSearchProviderAsync(
            provider.Id, provider.Kind.ToString(), apiKey, provider.EndpointUrl, cancellationToken).ConfigureAwait(false);
        if (invalidCode is not null) throw new InvalidOperationException(invalidCode);
    }

    private async Task RecordRaceUsageAsync(SearchRequestRecord record)
    {
        var acquired = false;
        try
        {
            // Do not expire records just because a previous write is still in progress.
            await _raceUsageWriter.WaitAsync(_raceUsageShutdown.Token).ConfigureAwait(false);
            acquired = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_raceUsageShutdown.Token);
            timeout.CancelAfter(UsageWriteTimeout);
            await TryRecordAsync(record, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_raceUsageShutdown.IsCancellationRequested)
        {
            // DisposeAsync reports a single warning when the shutdown deadline is reached.
        }
        finally
        {
            if (acquired)
                _raceUsageWriter.Release();
            _raceUsageSlots.Release();
        }
    }

    private async Task TryRecordAsync(SearchRequestRecord record, CancellationToken cancellationToken = default)
    {
        if (_searchUsageStore is null)
        {
            return;
        }

        try
        {
            await _searchUsageStore.RecordAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to record search usage metadata.");
        }
    }

    private async Task PersistQuotaAsync(string providerId, DateOnly today)
    {
        if (_configurationRepository is null)
        {
            return;
        }

        await _quotaPersistenceLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var usage = _quotaManager.GetUsage(providerId, today);
            await _configurationRepository.UpdateSearchQuotaAsync(
                new StoredSearchQuota(
                    usage.ProviderId,
                    usage.UsedToday,
                    usage.UsedThisMonth,
                    usage.TotalUsed,
                    usage.LastResetDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    usage.ConsecutiveFailures,
                    usage.CircuitBreakerUntilUtc?.UtcDateTime),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to persist search quota state for provider {ProviderId}.", providerId);
        }
        finally
        {
            _quotaPersistenceLock.Release();
        }
    }

    private static SearchResponse AttachProvider(SearchResponse response, SearchProviderConfig provider)
        => response with { UpstreamProviderId = provider.Id, UpstreamProviderName = provider.Name };

    private async Task<SearchResponse> ExecuteSequentialAsync(
        SearchQuery query,
        IReadOnlyList<SearchCandidate> candidates,
        IReadOnlyDictionary<string, string?> apiKeys,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var timedOut = false;
        SearchResponse? emptyFallback = null;
        var rateLimited = false;
        var quotaBlocked = false;
        var circuitBlocked = false;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = await ExecuteCandidateAttemptAsync(query, candidate, apiKeys, cancellationToken).ConfigureAwait(false);
            await attempt.PersistenceTask.WaitAsync(cancellationToken).ConfigureAwait(false);

            switch (attempt.Status)
            {
                case SearchAttemptStatus.RateLimited:
                    rateLimited = true;
                    _logger.LogWarning("Search provider {ProviderId} exceeded its requests-per-minute limit.", candidate.Config.Id);
                    continue;
                case SearchAttemptStatus.QuotaExceeded:
                    quotaBlocked = true;
                    _logger.LogWarning("Search provider {ProviderId} has no remaining hard quota.", candidate.Config.Id);
                    continue;
                case SearchAttemptStatus.CircuitOpen:
                    circuitBlocked = true;
                    _logger.LogWarning("Search provider {ProviderId} is blocked by its circuit breaker.", candidate.Config.Id);
                    continue;
                case SearchAttemptStatus.Cancelled:
                    cancellationToken.ThrowIfCancellationRequested();
                    errors.Add(candidate.Config.Id);
                    _logger.LogWarning("Search provider '{ProviderId}' cancelled its call without a request cancellation.", candidate.Config.Id);
                    continue;
                case SearchAttemptStatus.TimedOut:
                    timedOut = true;
                    break;
                case SearchAttemptStatus.Failed:
                    errors.Add(candidate.Config.Id);
                    _logger.LogWarning("Search provider '{ProviderId}' failed with {ExceptionType}; falling over to next candidate.", candidate.Config.Id, attempt.Error?.GetType().Name ?? "Unknown");
                    continue;
                case SearchAttemptStatus.Succeeded:
                    var response = AttachProvider(attempt.Response!, candidate.Config);
                    if (response.Results.Count == 0)
                    {
                        emptyFallback ??= response;
                        _logger.LogWarning("Search provider '{ProviderId}' returned 0 results; falling over to next candidate.", candidate.Config.Id);
                        continue;
                    }

                    return response;
            }
        }

        if (emptyFallback is not null)
        {
            return emptyFallback;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (timedOut && errors.Count == 0) throw new TimeoutException("Search upstream timed out.");
        if (errors.Count == 0 && (quotaBlocked || circuitBlocked))
        {
            throw new InvalidOperationException("no_search_providers_available");
        }

        if (rateLimited && errors.Count == 0)
        {
            throw new InvalidOperationException("search_rate_limited");
        }

        throw new HttpRequestException("All available search providers failed.");
    }

    private async Task<SearchResponse> ExecuteRaceAsync(
        SearchQuery query,
        IReadOnlyList<SearchCandidate> candidates,
        IReadOnlyDictionary<string, string?> apiKeys,
        CancellationToken cancellationToken)
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var allTasks = candidates
            .Select(candidate => ExecuteCandidateAttemptAsync(query, candidate, apiKeys, linkedCts.Token))
            .ToArray();
        var pendingTasks = allTasks.ToList();
        var settlementTransferred = false;
        try
        {

            SearchResponse? emptyFallback = null;
            var rateLimited = false;
            var quotaBlocked = false;
            var circuitBlocked = false;
            var upstreamFailed = false;
            var timedOut = false;
            while (pendingTasks.Count > 0)
            {
                var finished = await Task.WhenAny(pendingTasks).WaitAsync(cancellationToken).ConfigureAwait(false);
                pendingTasks.Remove(finished);
                var attempt = await finished.ConfigureAwait(false);

                switch (attempt.Status)
                {
                    case SearchAttemptStatus.RateLimited:
                        rateLimited = true;
                        _logger.LogWarning("Search race candidate {ProviderId} exceeded its requests-per-minute limit.", attempt.Candidate.Config.Id);
                        break;
                    case SearchAttemptStatus.QuotaExceeded:
                        quotaBlocked = true;
                        _logger.LogWarning("Search race candidate {ProviderId} has no remaining hard quota.", attempt.Candidate.Config.Id);
                        break;
                    case SearchAttemptStatus.CircuitOpen:
                        circuitBlocked = true;
                        _logger.LogWarning("Search race candidate {ProviderId} is blocked by its circuit breaker.", attempt.Candidate.Config.Id);
                        break;
                    case SearchAttemptStatus.TimedOut:
                        timedOut = true;
                        break;
                    case SearchAttemptStatus.Failed:
                        upstreamFailed = true;
                        _logger.LogWarning("A race candidate {ProviderId} failed with {ExceptionType}.", attempt.Candidate.Config.Id, attempt.Error?.GetType().Name ?? "Unknown");
                        break;
                    case SearchAttemptStatus.Cancelled:
                        if (cancellationToken.IsCancellationRequested)
                        {
                            upstreamFailed = true;
                            _logger.LogDebug("Search race candidate {ProviderId} was cancelled by the request.", attempt.Candidate.Config.Id);
                        }
                        break;
                    case SearchAttemptStatus.Succeeded:
                        var response = AttachProvider(attempt.Response!, attempt.Candidate.Config);
                        if (response.Results.Count == 0)
                        {
                            emptyFallback ??= response;
                            _logger.LogWarning("Search race candidate '{ProviderId}' returned 0 results; waiting for a non-empty result.", attempt.Candidate.Config.Id);
                            break;
                        }

                        TrackRaceSettlement(allTasks, linkedCts);
                        settlementTransferred = true;
                        cancellationToken.ThrowIfCancellationRequested();
                        _logger.LogInformation("Search race won by provider '{ProviderId}' ({ProviderName}) in {ElapsedMs}ms.", attempt.Candidate.Config.Id, attempt.Candidate.Config.Name, response.ElapsedMilliseconds);
                        return response;
                }
            }

            await AwaitCandidateSettlementsAsync(allTasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (emptyFallback is not null)
            {
                return emptyFallback;
            }

            if (timedOut && !upstreamFailed) throw new TimeoutException("Search upstream timed out.");
            if (!upstreamFailed && (quotaBlocked || circuitBlocked))
            {
                throw new InvalidOperationException("no_search_providers_available");
            }

            if (rateLimited && !upstreamFailed)
            {
                throw new InvalidOperationException("search_rate_limited");
            }

            throw new HttpRequestException("All search race candidates failed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !settlementTransferred)
        {
            TrackRaceSettlement(allTasks, linkedCts);
            settlementTransferred = true;
            throw;
        }
        finally
        {
            if (!settlementTransferred) linkedCts.Dispose();
        }
    }

    private async Task<SearchAttemptResult> ExecuteCandidateAttemptAsync(
        SearchQuery query,
        SearchCandidate candidate,
        IReadOnlyDictionary<string, string?> apiKeys,
        CancellationToken cancellationToken)
    {
        var config = candidate.Config;
        if (cancellationToken.IsCancellationRequested)
        {
            return new SearchAttemptResult(candidate, SearchAttemptStatus.Cancelled, null, null, Task.CompletedTask);
        }

        ISearchUpstreamAdapter adapter;
        apiKeys.TryGetValue(config.Id, out var apiKey);
        try
        {
            adapter = SearchAdapterFactory.Create(config, apiKey, _httpClientFactory.CreateClient("SearchUpstreamClient"));
        }
        catch (Exception exception)
        {
            return new SearchAttemptResult(candidate, SearchAttemptStatus.Failed, null, exception, Task.CompletedTask);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new SearchAttemptResult(candidate, SearchAttemptStatus.Cancelled, null, null, Task.CompletedTask);
        }

        var admittedAt = _timeProvider.GetUtcNow();
        var admissionDate = DateOnly.FromDateTime(admittedAt.UtcDateTime);
        if (!_quotaManager.TryReserveAttempt(
                config.Id,
                config.Quota,
                admissionDate,
                admittedAt,
                out var reservation,
                out var admissionFailure))
        {
            var status = admissionFailure switch
            {
                SearchQuotaManager.AdmissionFailure.RequestsPerMinute => SearchAttemptStatus.RateLimited,
                SearchQuotaManager.AdmissionFailure.QuotaExceeded => SearchAttemptStatus.QuotaExceeded,
                SearchQuotaManager.AdmissionFailure.CircuitOpen => SearchAttemptStatus.CircuitOpen,
                _ => SearchAttemptStatus.Failed
            };
            return new SearchAttemptResult(candidate, status, null, null, Task.CompletedTask);
        }

        using (reservation!)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Cancelled, null, null, Task.CompletedTask);
            }

            try
            {
                await ValidateSearchCredentialAsync(config, apiKey, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Cancelled, null, exception, Task.CompletedTask);
            }
            catch (Exception exception)
            {
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Failed, null, exception, Task.CompletedTask);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Cancelled, null, null, Task.CompletedTask);
            }

            _logger.LogInformation("Attempting search with provider '{ProviderId}' ({ProviderName}).", config.Id, config.Name);
            if (cancellationToken.IsCancellationRequested)
            {
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Cancelled, null, null, Task.CompletedTask);
            }

            var dispatchStartedAt = _timeProvider.GetUtcNow();
            if (!reservation!.MarkStarted(dispatchStartedAt, out var startFailure, out var dispatchDate))
            {
                if (startFailure == SearchQuotaManager.AdmissionFailure.CircuitOpen)
                {
                    return new SearchAttemptResult(candidate, SearchAttemptStatus.CircuitOpen, null, null, Task.CompletedTask);
                }

                if (startFailure == SearchQuotaManager.AdmissionFailure.QuotaExceeded)
                {
                    return new SearchAttemptResult(candidate, SearchAttemptStatus.QuotaExceeded, null, null, Task.CompletedTask);
                }

                return new SearchAttemptResult(
                    candidate,
                    SearchAttemptStatus.Failed,
                    null,
                    new InvalidOperationException("search_quota_reservation_unavailable"),
                    Task.CompletedTask);
            }

            try
            {
                var response = await adapter.SearchAsync(query, cancellationToken).ConfigureAwait(false);
                reservation.CompleteSuccess();
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Succeeded, response, null, PersistQuotaAsync(config.Id, dispatchDate));
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                reservation.CompleteCancellation();
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Cancelled, null, exception, PersistQuotaAsync(config.Id, dispatchDate));
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                reservation.CompleteFailure(_timeProvider.GetUtcNow());
                return new SearchAttemptResult(candidate, SearchAttemptStatus.TimedOut, null, exception, PersistQuotaAsync(config.Id, dispatchDate));
            }
            catch (Exception exception)
            {
                reservation.CompleteFailure(_timeProvider.GetUtcNow());
                return new SearchAttemptResult(candidate, SearchAttemptStatus.Failed, null, exception, PersistQuotaAsync(config.Id, dispatchDate));
            }
        }
    }

    private async Task AwaitCandidateSettlementsAsync(IEnumerable<Task<SearchAttemptResult>> tasks)
    {
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        await Task.WhenAll(results.Select(static result => result.PersistenceTask)).ConfigureAwait(false);
    }

    private void TrackRaceSettlement(Task<SearchAttemptResult>[] tasks, CancellationTokenSource cancellation)
        => TrackBackgroundAccounting(ObserveRaceSettlementAsync(tasks, cancellation));

    private void TrackBackgroundAccounting(Task task)
    {
        var id = Interlocked.Increment(ref _nextAccountingId);
        _backgroundAccounting[id] = task;
        _ = RemoveAccountingAsync(id, task);
    }

    private async Task ObserveRaceSettlementAsync(Task<SearchAttemptResult>[] tasks, CancellationTokenSource cancellation)
    {
        using (cancellation)
        {
            await CancelRaceAsync(cancellation).ConfigureAwait(false);
            try { await AwaitCandidateSettlementsAsync(tasks).ConfigureAwait(false); }
            catch (Exception exception)
            {
                _logger.LogWarning("Search settlement failed with {ExceptionType}.", exception.GetType().Name);
            }
        }
    }

    private async Task RemoveAccountingAsync(long id, Task settlement)
    {
        try { await settlement.ConfigureAwait(false); }
        finally { _backgroundAccounting.TryRemove(id, out _); }
    }

    public async ValueTask DisposeAsync()
    {
        // ASP.NET shuts down request handling before disposing singleton services.
        try
        {
            await Task.WhenAll(_backgroundAccounting.Values).WaitAsync(TimeSpan.FromSeconds(65)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Timed out draining outstanding search accounting during shutdown.");
            // Signal cancellation without waiting for potentially stalled storage callbacks.
            _ = SignalUsageShutdownAsync();

        }
    }

    private async Task SignalUsageShutdownAsync()
    {
        try { await _raceUsageShutdown.CancelAsync().ConfigureAwait(false); }
        catch (Exception exception)
        {
            _logger.LogWarning("Search accounting shutdown callback failed with {ExceptionType}.", exception.GetType().Name);
        }
    }

    private async Task CancelRaceAsync(CancellationTokenSource cancellationTokenSource)
    {
        try
        {
            await cancellationTokenSource.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning("A search race cancellation callback failed with {ExceptionType}.", exception.GetType().Name);
        }
    }

    private enum SearchAttemptStatus
    {
        RateLimited,
        QuotaExceeded,
        CircuitOpen,
        Succeeded,
        Failed,
        Cancelled,
        TimedOut
    }

    private sealed record SearchAttemptResult(
        SearchCandidate Candidate,
        SearchAttemptStatus Status,
        SearchResponse? Response,
        Exception? Error,
        Task PersistenceTask);
}
