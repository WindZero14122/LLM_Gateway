using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

public sealed class BailianSearchAdapter(
    string providerId,
    string? apiKey,
    string? endpointUrl,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.Bailian;

    private readonly string _effectiveUrl = string.IsNullOrWhiteSpace(endpointUrl)
        ? "https://dashscope.aliyuncs.com/api/v1/apps/web-search/completion"
        : endpointUrl;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var requestObj = new JsonObject
        {
            ["input"] = new JsonObject
            {
                ["query"] = query.Query
            },
            ["parameters"] = new JsonObject
            {
                ["count"] = query.MaxResults
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, _effectiveUrl)
        {
            Content = new StringContent(requestObj.ToJsonString(), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Bailian search upstream returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        string? summary = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            // 百炼常见的 output.results 或 data.results
            JsonElement resultsEl = default;
            if (root.TryGetProperty("output", out var outputEl))
            {
                if (outputEl.TryGetProperty("text", out var textEl)) summary = textEl.GetString();
                if (outputEl.TryGetProperty("summary", out var sumEl)) summary = sumEl.GetString();
                if (outputEl.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
                {
                    resultsEl = resArr;
                }
            }
            else if (root.TryGetProperty("data", out var dataEl) && dataEl.TryGetProperty("results", out var resArr2) && resArr2.ValueKind == JsonValueKind.Array)
            {
                resultsEl = resArr2;
            }
            else if (root.TryGetProperty("results", out var resArr3) && resArr3.ValueKind == JsonValueKind.Array)
            {
                resultsEl = resArr3;
            }

            if (resultsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resultsEl.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? (item.TryGetProperty("link", out var l) ? l.GetString() ?? string.Empty : string.Empty) : string.Empty;
                    var snippet = item.TryGetProperty("content", out var c) ? c.GetString() ?? (item.TryGetProperty("snippet", out var s) ? s.GetString() ?? string.Empty : string.Empty) : string.Empty;

                    results.Add(new SearchResultItem(title, url, snippet));
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse Bailian search response: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, null, summary, sw.ElapsedMilliseconds, providerId, "Bailian");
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
