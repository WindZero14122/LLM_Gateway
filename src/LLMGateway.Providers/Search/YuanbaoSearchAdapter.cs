using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

/// <summary>
/// Tencent Yuanbao Search service API key adapter.
/// </summary>
public sealed class YuanbaoSearchAdapter(
    string providerId,
    string? apiKey,
    string? endpointUrl,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    private const string DefaultEndpoint = "https://api.wsa.cloud.tencent.com/SearchPro";

    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.Yuanbao;

    private readonly string _effectiveUrl = string.IsNullOrWhiteSpace(endpointUrl)
        ? DefaultEndpoint
        : endpointUrl;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Yuanbao Search requires a service API key.");
        }

        var stopwatch = Stopwatch.StartNew();
        var requestObject = new JsonObject
        {
            ["Query"] = query.Query
        };

        var freshness = MapFreshness(query.TimeRange);
        if (freshness is not null)
        {
            requestObject["Freshness"] = freshness;
        }

        var site = MapSiteFilter(query);
        if (site is not null)
        {
            requestObject["Site"] = site;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _effectiveUrl)
        {
            Content = new StringContent(requestObject.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Yuanbao Search upstream returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var results = ParseResults(body);
        var includeDomains = NormalizeDomains(query.IncludeDomains);
        var excludeDomains = NormalizeDomains(query.ExcludeDomains);
        var filteredResults = results
            .Where(result => includeDomains.Length == 0 || MatchesAnyDomain(result.Url, includeDomains))
            .Where(result => excludeDomains.Length == 0 || !MatchesAnyDomain(result.Url, excludeDomains))
            // Cnt is omitted because Tencent's 极速版 rejects it; apply the requested limit locally.
            .Take(Math.Max(0, query.MaxResults))
            .ToArray();

        stopwatch.Stop();
        return new SearchResponse(query.Query, filteredResults, null, null, stopwatch.ElapsedMilliseconds, providerId, "元宝搜索");
    }

    public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await SearchAsync(new SearchQuery("ping", MaxResults: 1), cancellationToken).ConfigureAwait(false);
            return response.Results.Count > 0 || response.ElapsedMilliseconds > 0;
        }
        catch
        {
            return false;
        }
    }

    private static List<SearchResultItem> ParseResults(string body)
    {
        var results = new List<SearchResultItem>();
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (TryGetProperty(root, "Response", out var responseElement) && responseElement.ValueKind == JsonValueKind.Object)
            {
                root = responseElement;
            }

            if (TryGetProperty(root, "Error", out _))
            {
                throw new InvalidOperationException("Yuanbao Search returned an upstream error response.");
            }

            if (!TryGetProperty(root, "Pages", out var pagesElement) || pagesElement.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (var pageElement in pagesElement.EnumerateArray())
            {
                JsonDocument? pageDocument = null;
                try
                {
                    JsonElement page;
                    if (pageElement.ValueKind == JsonValueKind.Object)
                    {
                        page = pageElement;
                    }
                    else if (pageElement.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(pageElement.GetString()))
                    {
                        pageDocument = JsonDocument.Parse(pageElement.GetString()!);
                        page = pageDocument.RootElement;
                    }
                    else
                    {
                        continue;
                    }

                    if (page.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var title = GetString(page, "title") ?? string.Empty;
                    var url = GetString(page, "url") ?? string.Empty;
                    var snippet = GetString(page, "content", "passage") ?? string.Empty;
                    var score = GetNumber(page, "score");
                    var publishedDate = ParseDate(GetString(page, "date"));
                    results.Add(new SearchResultItem(title, url, snippet, Score: score, PublishedDate: publishedDate));
                }
                catch (JsonException)
                {
                    // Pages are individually JSON-encoded; a malformed item should not discard valid pages.
                }
                finally
                {
                    pageDocument?.Dispose();
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse Yuanbao Search response: {ex.Message}", ex);
        }

        return results;
    }

    private static string? MapFreshness(string? timeRange)
    {
        if (string.IsNullOrWhiteSpace(timeRange))
        {
            return null;
        }

        var value = timeRange.Trim();
        switch (value.ToLowerInvariant())
        {
            case "day":
            case "today":
                return "d1";
            case "week":
                return "d7";
            case "month":
                return "m1";
            case "year":
                return "y1";
        }

        if (value.Length >= 2 && value[0] is 'd' or 'D' or 'm' or 'M' or 'y' or 'Y'
            && int.TryParse(value.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
        {
            var prefix = char.ToLowerInvariant(value[0]);
            var maximum = prefix switch { 'd' => 30, 'm' => 12, _ => 5 };
            if (amount is >= 1 && amount <= maximum)
            {
                return $"{prefix}{amount}";
            }
        }

        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return value;
        }

        var dateRange = value.Split(',', StringSplitOptions.TrimEntries);
        if (dateRange.Length == 2
            && DateOnly.TryParseExact(dateRange[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            && DateOnly.TryParseExact(dateRange[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return $"{dateRange[0]},{dateRange[1]}";
        }

        throw new NotSupportedException("Yuanbao Search time range must be day, week, month, year, dN/mN/yN, or an ISO date range.");
    }

    private static string? MapSiteFilter(SearchQuery query)
    {
        var includes = NormalizeDomains(query.IncludeDomains);
        var excludes = NormalizeDomains(query.ExcludeDomains);
        if (includes.Length == 1 && excludes.Length == 0)
        {
            return includes[0];
        }

        if (includes.Length == 0 && excludes.Length is > 0 and <= 5)
        {
            return $"exclude:{string.Join('|', excludes)}";
        }

        return null;
    }

    private static string[] NormalizeDomains(IReadOnlyList<string>? domains)
    {
        if (domains is null)
        {
            return [];
        }

        return domains
            .Where(domain => !string.IsNullOrWhiteSpace(domain))
            .Select(NormalizeDomain)
            .Where(domain => domain.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string NormalizeDomain(string domain)
    {
        var value = domain.Trim();
        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.IdnHost;
        }

        return Uri.TryCreate($"https://{value}", UriKind.Absolute, out var uri)
            ? uri.IdnHost
            : value.Trim('/');
    }

    private static bool MatchesAnyDomain(string url, IReadOnlyList<string> domains)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.IdnHost;
        return domains.Any(domain =>
            host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase));
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static double? GetNumber(JsonElement element, string name)
    {
        return TryGetProperty(element, name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number)
                ? number
                : null;
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}
