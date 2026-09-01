using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

public sealed class MetasoSearchAdapter(
    string providerId,
    string? apiKey,
    string? endpointUrl,
    HttpClient httpClient) : ISearchUpstreamAdapter
{
    public string ProviderId => providerId;
    public SearchProviderKind Kind => SearchProviderKind.Metaso;

    private readonly string _effectiveUrl = string.IsNullOrWhiteSpace(endpointUrl)
        ? "https://metaso.cn/api/v1/search"
        : endpointUrl;

    public async Task<SearchResponse> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var requestObj = new JsonObject
        {
            ["q"] = query.Query,
            ["size"] = query.MaxResults,
            ["includeSummary"] = true,
            ["includeRawContent"] = query.IncludeRawContent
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
            throw new HttpRequestException($"Metaso search upstream returned HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
        }

        var results = new List<SearchResultItem>();
        string? summary = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            JsonElement container = root;
            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            {
                container = dataEl;
            }

            if (container.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind == JsonValueKind.String)
            {
                summary = sumEl.GetString();
            }

            // 秘塔开放 API 真实结构：顶层 webpages 数组（兼容旧 snippets/results 字段）。
            JsonElement snippetsEl = default;
            if (container.TryGetProperty("webpages", out var wpArr) && wpArr.ValueKind == JsonValueKind.Array)
            {
                snippetsEl = wpArr;
            }
            else if (container.TryGetProperty("snippets", out var snArr) && snArr.ValueKind == JsonValueKind.Array)
            {
                snippetsEl = snArr;
            }
            else if (container.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                snippetsEl = resArr;
            }

            if (snippetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in snippetsEl.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var url = item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? string.Empty
                        : (item.TryGetProperty("link", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? string.Empty : string.Empty);
                    // 秘塔摘要字段为 snippet 或 summary（兼容 content）。
                    var snippet = item.TryGetProperty("snippet", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? string.Empty
                        : (item.TryGetProperty("summary", out var sm) && sm.ValueKind == JsonValueKind.String ? sm.GetString() ?? string.Empty
                        : (item.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? string.Empty : string.Empty));
                    var raw = item.TryGetProperty("raw_content", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;

                    // score：数值直接用；秘塔字符串档位 high/medium/low 映射 1.0/0.6/0.3。
                    double? score = null;
                    if (item.TryGetProperty("score", out var sc))
                    {
                        if (sc.ValueKind == JsonValueKind.Number && sc.TryGetDouble(out var d))
                        {
                            score = d;
                        }
                        else if (sc.ValueKind == JsonValueKind.String)
                        {
                            score = sc.GetString() switch
                            {
                                "high" => 1.0,
                                "medium" => 0.6,
                                "low" => 0.3,
                                _ => null
                            };
                        }
                    }

                    // 秘塔日期为中文格式（如 2026年07月19日），尝试解析。
                    DateTimeOffset? pubDate = null;
                    if (item.TryGetProperty("date", out var dt) && dt.ValueKind == JsonValueKind.String && dt.GetString() is { Length: > 0 } dateStr)
                    {
                        if (!DateTimeOffset.TryParse(dateStr, out var parsedDate))
                        {
                            var cn = System.Text.RegularExpressions.Regex.Match(dateStr, @"(\d{4})年(\d{1,2})月(\d{1,2})日");
                            if (cn.Success
                                && System.DateOnly.TryParseExact(
                                    $"{cn.Groups[1].Value}-{int.Parse(cn.Groups[2].Value):00}-{int.Parse(cn.Groups[3].Value):00}",
                                    "yyyy-MM-dd",
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    System.Globalization.DateTimeStyles.None,
                                    out var dOnly))
                            {
                                pubDate = new DateTimeOffset(dOnly.ToDateTime(System.TimeOnly.MinValue), TimeSpan.Zero);
                            }
                            else
                            {
                                pubDate = null;
                            }
                        }
                        else
                        {
                            pubDate = parsedDate;
                        }
                    }

                    results.Add(new SearchResultItem(title, url, snippet, raw, score, pubDate));
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to parse Metaso search response: {ex.Message}", ex);
        }

        sw.Stop();
        return new SearchResponse(query.Query, results, null, summary, sw.ElapsedMilliseconds, providerId, "Metaso");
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
