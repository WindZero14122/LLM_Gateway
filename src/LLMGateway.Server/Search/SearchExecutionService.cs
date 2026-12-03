using System.Diagnostics;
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
    ISearchProviderCredentialDispatchValidator? credentialDispatchValidator = null)
{
    private readonly object _syncLock = new();
    private readonly SemaphoreSlim _quotaPersistenceLock = new(1, 1);
    private List<SearchProviderConfig> _providers = [];
    private readonly Dictionary<string, string?> _apiKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISearchUsageStore? _searchUsageStore = searchUsageStore;
    private readonly IStoredGatewayConfigurationRepository? _configurationRepository = configurationRepository;
    private readonly GatewayRuntimeSnapshotStore? _runtimeSnapshots = runtimeSnapshots;
    private readonly ISearchProviderCredentialDispatchValidator? _credentialDispatchValidator = credentialDispatchValidator;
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
        var startedAtUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var response = await ExecuteSearchCoreAsync(query, cancellationToken).ConfigureAwait(false);
            await TryRecordAsync(new SearchRequestRecord(
                startedAtUtc,
                channel,
                response.UpstreamProviderId ?? string.Empty,
                response.UpstreamProviderName ?? string.Empty,
                response.Results.Count == 0 ? SearchRequestStatus.EmptyResults : SearchRequestStatus.Succeeded,
                stopwatch.ElapsedMilliseconds,
                response.Results.Count)).ConfigureAwait(false);
            return response;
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

    private async Task<SearchResponse> ExecuteSearchCoreAsync(SearchQuery query, CancellationToken cancellationToken)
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

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var now = DateTimeOffset.UtcNow;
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

        return currentStrategy == SearchRoutingStrategy.RaceSpeed
            ? await ExecuteRaceAsync(query, candidates, currentApiKeys, today, cancellationToken).ConfigureAwait(false)
            : await ExecuteSequentialAsync(query, candidates, currentApiKeys, today, now, cancellationToken).ConfigureAwait(false);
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

    private async Task TryRecordAsync(SearchRequestRecord record)
    {
        if (_searchUsageStore is null)
        {
            return;
        }

        try
        {
            await _searchUsageStore.RecordAsync(record, CancellationToken.None).ConfigureAwait(false);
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
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        SearchResponse? emptyFallback = null;
        var rateLimited = false;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var config = candidate.Config;
            apiKeys.TryGetValue(config.Id, out var apiKey);

            if (!_quotaManager.TryAcquireRequest(config.Id, config.Quota, DateTimeOffset.UtcNow))
            {
                rateLimited = true;
                _logger.LogWarning("Search provider {ProviderId} exceeded its requests-per-minute limit.", config.Id);
                continue;
            }

            try
            {
                await ValidateSearchCredentialAsync(config, apiKey, cancellationToken).ConfigureAwait(false);
                var adapter = SearchAdapterFactory.Create(config, apiKey, _httpClientFactory.CreateClient("SearchUpstreamClient"));
                _logger.LogInformation("Attempting search with provider '{ProviderId}' ({ProviderName}).", config.Id, config.Name);
                var response = AttachProvider(await adapter.SearchAsync(query, cancellationToken).ConfigureAwait(false), config);
                _quotaManager.RecordSuccess(config.Id, today);
                await PersistQuotaAsync(config.Id, today).ConfigureAwait(false);

                if (response.Results.Count == 0)
                {
                    emptyFallback ??= response;
                    _logger.LogWarning("Search provider '{ProviderId}' returned 0 results; falling over to next candidate.", config.Id);
                    continue;
                }

                return response;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _quotaManager.RecordFailure(config.Id, today, now);
                await PersistQuotaAsync(config.Id, today).ConfigureAwait(false);
                errors.Add(config.Id);
                _logger.LogWarning(exception, "Search provider '{ProviderId}' failed with {ExceptionType}; falling over to next candidate.", config.Id, exception.GetType().Name);
            }
        }

        if (emptyFallback is not null)
        {
            return emptyFallback;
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
        DateOnly today,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var availableCandidates = candidates.Where(c => !c.IsExceeded && !c.IsCircuitBroken).ToList();
        if (availableCandidates.Count == 0)
        {
            availableCandidates = [.. candidates];
        }

        var tasks = availableCandidates.Select(async candidate =>
        {
            var config = candidate.Config;
            try
            {
                if (!_quotaManager.TryAcquireRequest(config.Id, config.Quota, DateTimeOffset.UtcNow))
                {
                    throw new SearchRateLimitException(config.Id);
                }

                apiKeys.TryGetValue(config.Id, out var apiKey);
                await ValidateSearchCredentialAsync(config, apiKey, linkedCts.Token).ConfigureAwait(false);
                var adapter = SearchAdapterFactory.Create(config, apiKey, _httpClientFactory.CreateClient("SearchUpstreamClient"));
                var response = await adapter.SearchAsync(query, linkedCts.Token).ConfigureAwait(false);
                return new SearchRaceAttempt(candidate, response);
            }
            catch (SearchRateLimitException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new SearchProviderException(config.Id, exception);
            }
        }).ToList();

        SearchResponse? emptyFallback = null;
        var rateLimited = false;
        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);

            try
            {
                var attempt = await finished.ConfigureAwait(false);
                var winner = attempt.Candidate;
                var response = attempt.Response;
                _quotaManager.RecordSuccess(winner.Config.Id, today);
                await PersistQuotaAsync(winner.Config.Id, today).ConfigureAwait(false);
                var attached = AttachProvider(response, winner.Config);
                if (attached.Results.Count == 0)
                {
                    emptyFallback ??= attached;
                    _logger.LogWarning("Search race candidate '{ProviderId}' returned 0 results; waiting for a non-empty result.", winner.Config.Id);
                    continue;
                }

                linkedCts.Cancel();
                _ = ObserveCancelledRaceTasksAsync(tasks);
                _logger.LogInformation("Search race won by provider '{ProviderId}' ({ProviderName}) in {ElapsedMs}ms.", winner.Config.Id, winner.Config.Name, response.ElapsedMilliseconds);
                return attached;
            }
            catch (SearchRateLimitException exception)
            {
                rateLimited = true;
                _logger.LogWarning("Search race candidate {ProviderId} exceeded its requests-per-minute limit.", exception.ProviderId);
            }
            catch (SearchProviderException exception)
            {
                _quotaManager.RecordFailure(exception.ProviderId, today, DateTimeOffset.UtcNow);
                await PersistQuotaAsync(exception.ProviderId, today).ConfigureAwait(false);
                _logger.LogWarning(exception.InnerException, "A race candidate {ProviderId} failed with {ExceptionType}.", exception.ProviderId, exception.InnerException?.GetType().Name ?? exception.GetType().Name);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "A race candidate failed with {ExceptionType}.", exception.GetType().Name);
            }
        }

        if (emptyFallback is not null)
        {
            return emptyFallback;
        }

        if (rateLimited)
        {
            throw new InvalidOperationException("search_rate_limited");
        }

        throw new HttpRequestException("All search race candidates failed.");
    }

    private static async Task ObserveCancelledRaceTasksAsync(IEnumerable<Task> tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Losers are expected to observe cancellation; their outcomes are not the winner's response.
        }
    }

    private sealed record SearchRaceAttempt(SearchCandidate Candidate, SearchResponse Response);

    private sealed class SearchRateLimitException(string providerId) : Exception
    {
        public string ProviderId { get; } = providerId;
    }

    private sealed class SearchProviderException(string providerId, Exception innerException) : Exception(innerException.Message, innerException)
    {
        public string ProviderId { get; } = providerId;
    }
}
