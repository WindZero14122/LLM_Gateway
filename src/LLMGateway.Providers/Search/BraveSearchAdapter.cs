using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

public sealed class BraveSearchAdapter(
    string providerId,
    string? apiKey,
    string? endpointUrl,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.Brave;

    private readonly string _effectiveBaseUrl = string.IsNullOrWhiteSpace(endpointUrl)
        ? "https://api.search.brave.com/res/v1/web/search"
        : endpointUrl;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var uriBuilder = new UriBuilder(_effectiveBaseUrl);
        var qParams = $"q={Uri.EscapeDataString(query.Query)}&count={query.MaxResults}";
        if (!string.IsNullOrWhiteSpace(query.TimeRange))
        {
            // freshness: pd (day), pw (week), pm (month), py (year)
            var freshness = query.TimeRange.ToLowerInvariant() switch
            {
                "day" => "pd",
                "week" => "pw",
                "month" => "pm",
                "year" => "py",
                _ => query.TimeRange
            };
            qParams += $"&freshness={Uri.EscapeDataString(freshness)}";
        }

        uriBuilder.Query = string.IsNullOrWhiteSpace(uriBuilder.Query)
            ? qParams
            : uriBuilder.Query.TrimStart('?') + "&" + qParams;

        using var request = new HttpRequestMessage(HttpMethod.Get, uriBuilder.Uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Add("X-Subscription-Token", apiKey);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Brave search upstream returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("web", out var webEl) && webEl.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resArr.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var url = item.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    var description = item.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                    var pageAge = item.TryGetProperty("page_age", out var pa) && DateTimeOffset.TryParse(pa.GetString(), out var parsed) ? parsed : (DateTimeOffset?)null;

                    results.Add(new SearchResultItem(title, url, description, null, null, pageAge));
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse Brave search response: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, null, null, sw.ElapsedMilliseconds, providerId, "Brave");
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
