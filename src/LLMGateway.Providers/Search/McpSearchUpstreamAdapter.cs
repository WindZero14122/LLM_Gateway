using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

/// <summary>
/// MCP 上游搜索客户端适配器。
/// 支持将外部暴露搜索工具的 MCP Server（Streamable HTTP / SSE）接入为网关上游。
/// </summary>
public sealed class McpSearchUpstreamAdapter(
    string providerId,
    string? apiKey,
    string endpointUrl,
    string? customJsonConfig,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.Mcp;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();

        // 默认调用的 MCP 工具名称，可通过 customJsonConfig: {"toolName": "custom_search_tool"} 自定义
        var toolName = "web_search";
        if (!string.IsNullOrWhiteSpace(customJsonConfig))
        {
            try
            {
                using var configDoc = JsonDocument.Parse(customJsonConfig);
                if (configDoc.RootElement.TryGetProperty("toolName", out var tnEl) &&
                    tnEl.GetString() is { Length: > 0 } tn)
                {
                    toolName = tn;
                }
            }
            catch
            {
                // Ignore config parse errors, fallback to default toolName
            }
        }

        var rpcRequest = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Guid.NewGuid().ToString("N"),
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = new JsonObject
                {
                    ["query"] = query.Query,
                    ["q"] = query.Query,
                    ["count"] = query.MaxResults,
                    ["max_results"] = query.MaxResults,
                    ["search_depth"] = query.SearchDepth ?? "basic",
                    ["time_range"] = query.TimeRange
                }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = new StringContent(rpcRequest.ToJsonString(), Encoding.UTF8, "application/json")
        };

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Upstream MCP server returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        string? summary = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var errorEl))
            {
                var errMsg = errorEl.TryGetProperty("message", out var m) ? m.GetString() : errorEl.ToString();
                throw new InvalidOperationException($"Upstream MCP tool call returned RPC error: {errMsg}");
            }

            if (root.TryGetProperty("result", out var resultEl) &&
                resultEl.TryGetProperty("content", out var contentArr) &&
                contentArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var contentItem in contentArr.EnumerateArray())
                {
                    if (contentItem.TryGetProperty("type", out var typeEl) &&
                        typeEl.GetString() == "text" &&
                        contentItem.TryGetProperty("text", out var textEl) &&
                        textEl.GetString() is { Length: > 0 } text)
                    {
                        // 尝试将 text 解析为结构化 SearchResponse 或结果数组
                        try
                        {
                            using var innerDoc = JsonDocument.Parse(text);
                            var innerRoot = innerDoc.RootElement;

                            JsonElement itemsList = default;
                            if (innerRoot.TryGetProperty("results", out var r1) && r1.ValueKind == JsonValueKind.Array) itemsList = r1;
                            else if (innerRoot.TryGetProperty("data", out var r2) && r2.ValueKind == JsonValueKind.Array) itemsList = r2;
                            else if (innerRoot.ValueKind == JsonValueKind.Array) itemsList = innerRoot;

                            if (innerRoot.TryGetProperty("summary", out var sEl)) summary = sEl.GetString();

                            if (itemsList.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in itemsList.EnumerateArray())
                                {
                                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? (item.TryGetProperty("link", out var l) ? l.GetString() ?? string.Empty : string.Empty) : string.Empty;
                                    var snippet = item.TryGetProperty("snippet", out var sn) ? sn.GetString() ?? string.Empty : (item.TryGetProperty("content", out var c) ? c.GetString() ?? string.Empty : string.Empty);
                                    var raw = item.TryGetProperty("raw_content", out var rc) ? rc.GetString() : null;

                                    results.Add(new SearchResultItem(title, url, snippet, raw));
                                }
                            }
                        }
                        catch (JsonException)
                        {
                            // 纯文本输出：作为单个搜索摘要/结果返回
                            results.Add(new SearchResultItem(toolName, endpointUrl, text));
                        }
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse MCP response JSON: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, null, summary, sw.ElapsedMilliseconds, providerId, "McpClient");
    }

    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var res = await SearchAsync(new SearchQuery("ping", MaxResults: 1), cancellationToken).ConfigureAwait(false);
            return res.Results.Count > 0 || res.ElapsedMilliseconds > 0;
        }
        catch
        {
            return false;
        }
    }
}
