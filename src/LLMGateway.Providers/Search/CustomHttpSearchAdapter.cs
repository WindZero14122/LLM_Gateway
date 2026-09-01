using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

/// <summary>
/// 通用自定义 HTTP 搜索适配器。
/// 支持标准 POST / GET JSON 结构，兼容灵活的自定义搜索源。
/// </summary>
public sealed class CustomHttpSearchAdapter(
    string providerId,
    string? apiKey,
    string endpointUrl,
    string? customJsonConfig,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.CustomHttp;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var isPost = true;
        var headers = new Dictionary<string, string>();

        if (!string.IsNullOrWhiteSpace(customJsonConfig))
        {
            try
            {
                using var configDoc = JsonDocument.Parse(customJsonConfig);
                if (configDoc.RootElement.TryGetProperty("method", out var methodEl) &&
                    string.Equals(methodEl.GetString(), "GET", StringComparison.OrdinalIgnoreCase))
                {
                    isPost = false;
                }

                if (configDoc.RootElement.TryGetProperty("headers", out var headersEl) && headersEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in headersEl.EnumerateObject())
                    {
                        headers[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }
            }
            catch
            {
                // Ignore config parse errors, fallback to default POST
            }
        }

        HttpRequestMessage request;
        if (isPost)
        {
            request = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
            var reqObj = new JsonObject
            {
                ["query"] = query.Query,
                ["q"] = query.Query,
                ["max_results"] = query.MaxResults,
                ["count"] = query.MaxResults
            };
            request.Content = new StringContent(reqObj.ToJsonString(), Encoding.UTF8, "application/json");
        }
        else
        {
            var uriBuilder = new UriBuilder(endpointUrl);
            var qParams = $"q={Uri.EscapeDataString(query.Query)}&count={query.MaxResults}";
            uriBuilder.Query = string.IsNullOrWhiteSpace(uriBuilder.Query)
                ? qParams
                : uriBuilder.Query.TrimStart('?') + "&" + qParams;
            request = new HttpRequestMessage(HttpMethod.Get, uriBuilder.Uri);
        }

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        foreach (var (k, v) in headers)
        {
            var replacedVal = v.Replace("{apiKey}", apiKey ?? string.Empty, StringComparison.Ordinal);
            request.Headers.TryAddWithoutValidation(k, replacedVal);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Custom search upstream returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        string? summary = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("summary", out var sumEl)) summary = sumEl.GetString();
            else if (root.TryGetProperty("answer", out var ansEl)) summary = ansEl.GetString();

            JsonElement listEl = default;
            if (root.TryGetProperty("results", out var r1) && r1.ValueKind == JsonValueKind.Array) listEl = r1;
            else if (root.TryGetProperty("data", out var r2) && r2.ValueKind == JsonValueKind.Array) listEl = r2;
            else if (root.TryGetProperty("items", out var r3) && r3.ValueKind == JsonValueKind.Array) listEl = r3;
            else if (root.TryGetProperty("data", out var dObj) && dObj.TryGetProperty("results", out var r4) && r4.ValueKind == JsonValueKind.Array) listEl = r4;

            if (listEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in listEl.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? (item.TryGetProperty("link", out var l) ? l.GetString() ?? string.Empty : string.Empty) : string.Empty;
                    var snippet = item.TryGetProperty("snippet", out var s) ? s.GetString() ?? string.Empty : (item.TryGetProperty("content", out var c) ? c.GetString() ?? string.Empty : string.Empty);
                    var raw = item.TryGetProperty("raw_content", out var rc) ? rc.GetString() : null;

                    results.Add(new SearchResultItem(title, url, snippet, raw));
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse custom search response: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, null, summary, sw.ElapsedMilliseconds, providerId, "CustomHttp");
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
