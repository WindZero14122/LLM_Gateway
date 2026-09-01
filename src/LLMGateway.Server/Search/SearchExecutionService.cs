using System.Diagnostics;
using LLMGateway.Core.Search;
using LLMGateway.Providers.Search;

namespace LLMGateway.Server.Search;

/// <summary>
/// 统一搜索调度与执行中枢服务。
/// </summary>
public sealed class SearchExecutionService(
    SearchQuotaManager quotaManager,
    IHttpClientFactory httpClientFactory,
    ILogger<SearchExecutionService> logger)
{
    private readonly object _syncLock = new();
    private List<SearchProviderConfig> _providers = [];
    private readonly Dictionary<string, string?> _apiKeys = new(StringComparer.OrdinalIgnoreCase);
    private SearchRoutingStrategy _strategy = SearchRoutingStrategy.PriorityFailover;

    /// <summary>
    /// 更新当前配置快照。
    /// </summary>
    public void UpdateConfiguration(
        IEnumerable<SearchProviderConfig> providers,
        IDictionary<string, string?> apiKeys,
        SearchRoutingStrategy strategy)
    {
        lock (_syncLock)
        {
            _providers = providers.ToList();
            _apiKeys.Clear();
            foreach (var (k, v) in apiKeys)
            {
                _apiKeys[k] = v;
            }
            _strategy = strategy;
        }
    }

    public async Task<SearchResponse> ExecuteSearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Query);

        List<SearchProviderConfig> currentProviders;
        Dictionary<string, string?> currentApiKeys;
        SearchRoutingStrategy currentStrategy;

        lock (_syncLock)
        {
            currentProviders = [.. _providers];
            currentApiKeys = new Dictionary<string, string?>(_apiKeys, StringComparer.OrdinalIgnoreCase);
            currentStrategy = _strategy;
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var now = DateTimeOffset.UtcNow;
        var usages = quotaManager.GetAllUsages(today);

        var candidates = SearchRouter.SelectCandidates(
            currentProviders,
            usages,
            currentStrategy,
            today,
            now);

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("no_search_providers_available");
        }

        if (currentStrategy == SearchRoutingStrategy.RaceSpeed)
        {
            return await ExecuteRaceAsync(query, candidates, currentApiKeys, today, cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteSequentialAsync(query, candidates, currentApiKeys, today, now, cancellationToken).ConfigureAwait(false);
    }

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

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var config = candidate.Config;
            apiKeys.TryGetValue(config.Id, out var apiKey);

            try
            {
                var adapter = SearchAdapterFactory.Create(config, apiKey, httpClientFactory.CreateClient("SearchUpstreamClient"));
                logger.LogInformation("Attempting search query '{Query}' with provider '{ProviderId}' ({ProviderName}).", query.Query, config.Id, config.Name);

                var response = await adapter.SearchAsync(query, cancellationToken).ConfigureAwait(false);
                quotaManager.RecordSuccess(config.Id, today);

                if (response.Results.Count == 0)
                {
                    // 上游调用成功但解析出 0 条：不立即返回，记住空响应并继续尝试
                    // 下一个候选（解析不匹配/关键词无命中时仍有其他源可兜底）。
                    emptyFallback ??= response;
                    logger.LogWarning("Search provider '{ProviderId}' returned 0 results; falling over to next candidate.", config.Id);
                    continue;
                }

                return response;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                quotaManager.RecordFailure(config.Id, today, now);
                var err = $"{config.Name} ({config.Id}): {ex.Message}";
                errors.Add(err);
                logger.LogWarning(ex, "Search provider '{ProviderId}' failed: {Error}. Falling over to next candidate.", config.Id, ex.Message);
            }
        }

        // 全部候选都空/失败：若有"成功但空"的响应则返回它（HTTP 200 + 空结果），
        // 而不是抛错——调用方仍能得到规范的响应结构。
        if (emptyFallback is not null)
        {
            return emptyFallback;
        }

        throw new HttpRequestException($"All available search providers failed: {string.Join(" | ", errors)}");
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
            apiKeys.TryGetValue(config.Id, out var apiKey);
            var adapter = SearchAdapterFactory.Create(config, apiKey, httpClientFactory.CreateClient("SearchUpstreamClient"));
            var res = await adapter.SearchAsync(query, linkedCts.Token).ConfigureAwait(false);
            return (Candidate: candidate, Response: res);
        }).ToList();

        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);

            try
            {
                var (winner, response) = await finished.ConfigureAwait(false);
                linkedCts.Cancel(); // 取消其余并发任务
                quotaManager.RecordSuccess(winner.Config.Id, today);
                logger.LogInformation("Search race won by provider '{ProviderId}' ({ProviderName}) in {ElapsedMs}ms.",
                    winner.Config.Id, winner.Config.Name, response.ElapsedMilliseconds);
                return response;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A race candidate failed: {Message}", ex.Message);
            }
        }

        throw new HttpRequestException("All search race candidates failed.");
    }
}
