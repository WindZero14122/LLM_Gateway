using System.Diagnostics;
using System.Text.Json;
using LLMGateway.Core.Search;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LLMGateway.Providers.Search;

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
        var stopwatch = Stopwatch.StartNew();
        var toolName = "web_search";
        if (!string.IsNullOrWhiteSpace(customJsonConfig))
        {
            using var config = JsonDocument.Parse(customJsonConfig);
            if (ReadString(config.RootElement, "toolName") is { Length: > 0 } name) toolName = name;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (httpClient.Timeout != Timeout.InfiniteTimeSpan) timeout.CancelAfter(httpClient.Timeout);
        CallToolResult result;
        try
        {
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(endpointUrl),
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                MaxReconnectionAttempts = 0,
                AdditionalHeaders = string.IsNullOrWhiteSpace(apiKey)
                    ? null
                    : new Dictionary<string, string> { ["Authorization"] = $"Bearer {apiKey}" }
            }, httpClient, ownsHttpClient: false);
            await using var mcp = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token).ConfigureAwait(false);
            var arguments = new Dictionary<string, object?>
            {
                ["query"] = query.Query, ["q"] = query.Query,
                ["count"] = query.MaxResults, ["max_results"] = query.MaxResults,
                ["search_depth"] = query.SearchDepth ?? "basic", ["time_range"] = query.TimeRange
            };
            result = await mcp.CallToolAsync(toolName, arguments, cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("MCP search upstream timed out.");
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("MCP search upstream timed out.");
        }
        catch (Exception)
        {
            throw new InvalidOperationException("MCP search upstream call failed.");
        }

        if (result.IsError == true) throw new InvalidOperationException("MCP search tool reported an error.");

        var maxResults = Math.Clamp(query.MaxResults, 0, 100);
        List<SearchResultItem> results = [];
        string? summary = null;
        if (result.StructuredContent is { } structured)
        {
            ParseResults(structured, results, maxResults, ref summary);
        }

        if (results.Count == 0 && summary is null)
        {
            foreach (var item in result.Content.OfType<TextContentBlock>())
            {
                if (results.Count >= maxResults) break;
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(item.Text);
                    ParseResults(doc.RootElement, results, maxResults, ref summary);
                }
                catch (JsonException)
                {
                    results.Add(new SearchResultItem(toolName, string.Empty, item.Text));
                }
            }
        }

        return new SearchResponse(query.Query, results, null, summary, stopwatch.ElapsedMilliseconds, providerId, "McpClient");
    }

    private static void ParseResults(JsonElement root, List<SearchResultItem> results, int maxResults, ref string? summary)
    {
        var items = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            summary ??= ReadString(root, "summary");
            if (!root.TryGetProperty("results", out items) || items.ValueKind != JsonValueKind.Array)
                root.TryGetProperty("data", out items);
        }

        if (items.ValueKind != JsonValueKind.Array) return;
        foreach (var item in items.EnumerateArray())
        {
            if (results.Count >= maxResults) return;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var title = ReadString(item, "title");
            var url = ReadString(item, "url") ?? ReadString(item, "link");
            var snippet = ReadString(item, "snippet") ?? ReadString(item, "content");
            var raw = ReadString(item, "raw_content");
            if (title is null && url is null && snippet is null && raw is null) continue;
            results.Add(new SearchResultItem(title ?? string.Empty, url ?? string.Empty, snippet ?? string.Empty, raw));
        }
    }

    private static string? ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SearchAsync(new SearchQuery("ping", MaxResults: 1), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }
}
