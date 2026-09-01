using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

public sealed class TavilySearchAdapter(
    string providerId,
    string? apiKey,
    string? endpointUrl,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.Tavily;

    private readonly string _effectiveUrl = string.IsNullOrWhiteSpace(endpointUrl)
        ? "https://api.tavily.com/search"
        : endpointUrl;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var requestObj = new JsonObject
        {
            ["api_key"] = apiKey ?? string.Empty,
            ["query"] = query.Query,
            ["max_results"] = query.MaxResults,
            ["search_depth"] = query.SearchDepth ?? "basic",
            ["include_raw_content"] = query.IncludeRawContent,
            ["include_images"] = query.IncludeImages
        };

        if (!string.IsNullOrWhiteSpace(query.TimeRange))
        {
            requestObj["time_range"] = query.TimeRange;
        }

        if (query.IncludeDomains is { Count: > 0 } inc)
        {
            var arr = new JsonArray();
            foreach (var d in inc) arr.Add(d);
            requestObj["include_domains"] = arr;
        }

        if (query.ExcludeDomains is { Count: > 0 } exc)
        {
            var arr = new JsonArray();
            foreach (var d in exc) arr.Add(d);
            requestObj["exclude_domains"] = arr;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _effectiveUrl)
        {
            Content = new StringContent(requestObj.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Tavily search upstream returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        var images = new List<string>();
        string? summary = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("answer", out var answerEl) && answerEl.ValueKind == JsonValueKind.String)
            {
                summary = answerEl.GetString();
            }

            if (root.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resultsEl.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    var content = item.TryGetProperty("content", out var c) ? c.GetString() ?? string.Empty : string.Empty;
                    var rawContent = item.TryGetProperty("raw_content", out var rc) ? rc.GetString() : null;
                    var score = item.TryGetProperty("score", out var sc) && sc.TryGetDouble(out var d) ? d : (double?)null;
                    var pubDate = item.TryGetProperty("published_date", out var pd) && DateTimeOffset.TryParse(pd.GetString(), out var dto) ? dto : (DateTimeOffset?)null;

                    results.Add(new SearchResultItem(title, url, content, rawContent, score, pubDate));
                }
            }

            if (root.TryGetProperty("images", out var imagesEl) && imagesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in imagesEl.EnumerateArray())
                {
                    if (img.ValueKind == JsonValueKind.String && img.GetString() is { Length: > 0 } imgUrl)
                    {
                        images.Add(imgUrl);
                    }
                    else if (img.ValueKind == JsonValueKind.Object && img.TryGetProperty("url", out var u) && u.GetString() is { Length: > 0 } objImgUrl)
                    {
                        images.Add(objImgUrl);
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse Tavily search response: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, images, summary, sw.ElapsedMilliseconds, providerId, "Tavily");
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
