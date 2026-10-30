using System.Text.Json.Serialization;

namespace LLMGateway.Core.Search;

/// <summary>
/// 统一搜索请求参数契约。
/// </summary>
public sealed record SearchQuery(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("max_results")] int MaxResults = 5,
    [property: JsonPropertyName("search_depth")] string? SearchDepth = "basic",
    [property: JsonPropertyName("time_range")] string? TimeRange = null,
    [property: JsonPropertyName("include_raw_content")] bool IncludeRawContent = false,
    [property: JsonPropertyName("include_images")] bool IncludeImages = false,
    [property: JsonPropertyName("include_domains")] IReadOnlyList<string>? IncludeDomains = null,
    [property: JsonPropertyName("exclude_domains")] IReadOnlyList<string>? ExcludeDomains = null,
    // Internal scheduling hint used by the Anthropic/DSH compatibility adapter;
    // it must never be confused with the number of returned search results.
    [property: JsonIgnore] int? MaxProviderAttempts = null);

/// <summary>
/// 单条搜索结果项。
/// </summary>
public sealed record SearchResultItem(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("snippet")] string Snippet,
    [property: JsonPropertyName("raw_content")] string? RawContent = null,
    [property: JsonPropertyName("score")] double? Score = null,
    [property: JsonPropertyName("published_date")] DateTimeOffset? PublishedDate = null,
    [property: JsonPropertyName("author")] string? Author = null);

/// <summary>
/// 统一搜索响应契约。
/// </summary>
public sealed record SearchResponse(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("results")] IReadOnlyList<SearchResultItem> Results,
    [property: JsonPropertyName("images")] IReadOnlyList<string>? Images = null,
    [property: JsonPropertyName("summary")] string? Summary = null,
    [property: JsonPropertyName("elapsed_ms")] long ElapsedMilliseconds = 0,
    [property: JsonPropertyName("upstream_provider_id")] string? UpstreamProviderId = null,
    [property: JsonPropertyName("upstream_provider_name")] string? UpstreamProviderName = null);

/// <summary>
/// 搜索上游适配器类型。
/// </summary>
public enum SearchProviderKind
{
    Tavily,
    Bailian,
    Metaso,
    Serper,
    Brave,
    SearXNG,
    CustomHttp,
    Mcp,
    Yuanbao
}

/// <summary>
/// 搜索调度策略。
/// </summary>
public enum SearchRoutingStrategy
{
    /// <summary>按优先级降级：优先高优先级，失败/超额自动切入下一级。</summary>
    PriorityFailover,

    /// <summary>按配额轮转：当前源今日/本月配额耗尽后，自动顺延到下一个有额度的源。</summary>
    QuotaRollover,

    /// <summary>按权重比例分配：按权重随机负载均衡分流。</summary>
    WeightedRandom,

    /// <summary>免费/低成本优先：优先消耗免费/包月额度，耗尽后走低成本源。</summary>
    CostFirst,

    /// <summary>并发竞速：同时向多个可用源发起请求，首个返回有效结果获胜并取消其他。</summary>
    RaceSpeed
}

/// <summary>
/// 配额上限配置。
/// </summary>
public sealed record SearchQuotaConfig(
    int? DailyLimit = null,
    int? MonthlyLimit = null,
    long? TotalLimit = null,
    int? RequestsPerMinute = null);

/// <summary>
/// 搜索供应商配置模型。
/// </summary>
public sealed record SearchProviderConfig(
    string Id,
    string Name,
    SearchProviderKind Kind,
    string EndpointUrl,
    int Priority = 1,
    int Weight = 1,
    decimal? CostPerSearch = null,
    bool Enabled = true,
    SearchQuotaConfig? Quota = null,
    string? CustomJsonConfig = null);

/// <summary>
/// 搜索配额使用跟踪状态。
/// </summary>
public sealed record SearchQuotaUsage(
    string ProviderId,
    int UsedToday,
    int UsedThisMonth,
    long TotalUsed,
    DateOnly LastResetDate,
    int ConsecutiveFailures = 0,
    DateTimeOffset? CircuitBreakerUntilUtc = null)
{
    /// <summary>检查指定配额规则下当前是否已超额。</summary>
    public bool IsQuotaExceeded(SearchQuotaConfig? config, DateOnly today)
    {
        if (config is null)
        {
            return false;
        }

        var effectiveUsedToday = LastResetDate == today ? UsedToday : 0;
        var effectiveUsedThisMonth = (LastResetDate.Year == today.Year && LastResetDate.Month == today.Month) ? UsedThisMonth : 0;

        if (config.DailyLimit is int daily && effectiveUsedToday >= daily)
        {
            return true;
        }

        if (config.MonthlyLimit is int monthly && effectiveUsedThisMonth >= monthly)
        {
            return true;
        }

        if (config.TotalLimit is long total && TotalUsed >= total)
        {
            return true;
        }

        return false;
    }

    /// <summary>检查当前是否处于熔断冷却中。</summary>
    public bool IsCircuitBroken(DateTimeOffset now)
    {
        return CircuitBreakerUntilUtc.HasValue && CircuitBreakerUntilUtc.Value > now;
    }
}

/// <summary>
/// 上游搜索适配器抽象契约。
/// </summary>
public interface ISearchUpstreamAdapter
{
    string ProviderId { get; }
    SearchProviderKind Kind { get; }
    Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default);
    Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default);
}
