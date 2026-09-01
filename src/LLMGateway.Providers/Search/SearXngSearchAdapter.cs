using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

public sealed class SearXngSearchAdapter(
    string providerId,
    string? apiKey,
    string? endpointUrl,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.SearXNG;

    private readonly string _effectiveBaseUrl = string.IsNullOrWhiteSpace(endpointUrl)
        ? "http://127.0.0.1:8080/search"
        : endpointUrl;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var uriBuilder = new UriBuilder(_effectiveBaseUrl);
        var qParams = $"q={Uri.EscapeDataString(query.Query)}&format=json";
        if (!string.IsNullOrWhiteSpace(query.TimeRange))
        {
            var tr = query.TimeRange.ToLowerInvariant() switch
            {
                "day" => "day",
                "week" => "week",
                "month" => "month",
                "year" => "year",
                _ => query.TimeRange
            };
            qParams += $"&time_range={Uri.EscapeDataString(tr)}";
        }

        uriBuilder.Query = string.IsNullOrWhiteSpace(uriBuilder.Query)
            ? qParams
            : uriBuilder.Query.TrimStart('?') + "&" + qParams;

        using var request = new HttpRequestMessage(HttpMethod.Get, uriBuilder.Uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"SearXNG search upstream returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                var count = 0;
                foreach (var item in resArr.EnumerateArray())
                {
                    if (count >= query.MaxResults) break;
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    var content = item.TryGetProperty("content", out var c) ? c.GetString() ?? string.Empty : string.Empty;
                    var score = item.TryGetProperty("score", out var s) && s.TryGetDouble(out var d) ? d : (double?)null;
                    var pubDate = item.TryGetProperty("publishedDate", out var pd) && DateTimeOffset.TryParse(pd.GetString(), out var parsed) ? parsed : (DateTimeOffset?)null;

                    results.Add(new SearchResultItem(title, url, content, null, score, pubDate));
                    count++;
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse SearXNG search response: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, null, null, sw.ElapsedMilliseconds, providerId, "SearXNG");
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
