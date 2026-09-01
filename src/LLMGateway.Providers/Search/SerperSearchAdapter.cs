using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

public sealed class SerperSearchAdapter(
    string providerId,
    string? apiKey,
    string? endpointUrl,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.Serper;

    private readonly string _effectiveUrl = string.IsNullOrWhiteSpace(endpointUrl)
        ? "https://google.serper.dev/search"
        : endpointUrl;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var requestObj = new JsonObject
        {
            ["q"] = query.Query,
            ["num"] = query.MaxResults
        };

        if (!string.IsNullOrWhiteSpace(query.TimeRange))
        {
            // Serper tbs format: qdr:d (day), qdr:w (week), qdr:m (month), qdr:y (year)
            requestObj["tbs"] = query.TimeRange.ToLowerInvariant() switch
            {
                "day" => "qdr:d",
                "week" => "qdr:w",
                "month" => "qdr:m",
                "year" => "qdr:y",
                _ => query.TimeRange
            };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _effectiveUrl)
        {
            Content = new StringContent(requestObj.ToJsonString(), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Add("X-API-KEY", apiKey);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Serper search upstream returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        var images = new List<string>();
        string? summary = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("answerBox", out var abEl) && abEl.TryGetProperty("snippet", out var snEl))
            {
                summary = snEl.GetString();
            }

            if (root.TryGetProperty("organic", out var organicEl) && organicEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in organicEl.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var url = item.TryGetProperty("link", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    var snippet = item.TryGetProperty("snippet", out var c) ? c.GetString() ?? string.Empty : string.Empty;
                    var position = item.TryGetProperty("position", out var pos) && pos.TryGetInt32(out var p) ? (double?)p : null;
                    var dateStr = item.TryGetProperty("date", out var d) ? d.GetString() : null;
                    DateTimeOffset? pubDate = null;
                    if (!string.IsNullOrWhiteSpace(dateStr) && DateTimeOffset.TryParse(dateStr, out var parsed))
                    {
                        pubDate = parsed;
                    }

                    results.Add(new SearchResultItem(title, url, snippet, null, position, pubDate));
                }
            }

            if (root.TryGetProperty("images", out var imagesEl) && imagesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in imagesEl.EnumerateArray())
                {
                    if (img.TryGetProperty("imageUrl", out var iu) && iu.GetString() is { Length: > 0 } url)
                    {
                        images.Add(url);
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse Serper search response: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, images, summary, sw.ElapsedMilliseconds, providerId, "Serper");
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
