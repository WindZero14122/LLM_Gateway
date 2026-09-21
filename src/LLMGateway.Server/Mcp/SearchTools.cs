using System.Text.Json;
using LLMGateway.Core.Search;
using LLMGateway.Server.Search;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

/// <summary>
/// MCP 统一搜索工具集（web_search）。由 MCP SDK 反射注册，
/// 供各类 AI Agent 客户端通过 /mcp 统一调用。
/// </summary>
[McpServerToolType]
public sealed class SearchTools(
    GatewayRuntimeConfiguration configuration,
    SearchExecutionService searchService)
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false
    };

    /// <summary>
    /// 全网智能统一搜索工具。聚合多搜索上游，自动执行配额与故障转移调度，返回高权威网页摘要和链接列表。
    /// </summary>
    /// <param name="query">搜索关键词或查询意图</param>
    /// <param name="count">期望返回的网页结果最大条数（默认 5 条）</param>
    /// <param name="searchDepth">搜索深度：basic（常规快速）或 advanced（深度聚合）</param>
    /// <param name="timeRange">时间范围限定：day（近一天）、week（近一周）、month（近一月）、year（近一年）</param>
    /// <param name="includeRawContent">是否尝试抓取网页正文详情</param>
    [McpServerTool]
    public async Task<string> WebSearchAsync(
        string query,
        int count = 5,
        string? searchDepth = "basic",
        string? timeRange = null,
        bool includeRawContent = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        if (!configuration.SearchEnabled)
        {
            throw new InvalidOperationException("search_proxy_disabled");
        }

        var searchQuery = new SearchQuery(
            Query: query,
            MaxResults: count is > 0 ? count : 5,
            SearchDepth: searchDepth,
            TimeRange: timeRange,
            IncludeRawContent: includeRawContent);

        try
        {
            var response = await searchService.ExecuteSearchAsync(searchQuery, cancellationToken, SearchRequestChannel.Mcp).ConfigureAwait(false);
            return JsonSerializer.Serialize(response, JsonOpts);
        }
        catch (InvalidOperationException ex) when (ex.Message == "no_search_providers_available")
        {
            throw new InvalidOperationException("no_search_providers_available");
        }
        catch (InvalidOperationException ex) when (ex.Message == "search_rate_limited")
        {
            throw new InvalidOperationException("search_rate_limited");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("search_upstream_error", ex);
        }
    }
}
