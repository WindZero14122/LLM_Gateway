using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Search;
using LLMGateway.Providers.Search;

namespace LLMGateway.Tests;

public sealed class YuanbaoSearchAdapterTests
{
    [Fact]
    public async Task SearchAsync_UsesServiceApiKeyAndMapsTencentPages()
    {
        var pages = new[]
        {
            JsonSerializer.Serialize(new
            {
                title = "First result",
                url = "https://example.com/first",
                passage = "Standard summary",
                content = "Dynamic summary",
                score = 0.92,
                date = "2026-10-29"
            }),
            JsonSerializer.Serialize(new
            {
                title = "Second result",
                url = "https://sub.example.com/second",
                passage = "Second summary"
            }),
            JsonSerializer.Serialize(new
            {
                title = "Outside result",
                url = "https://outside.test/page",
                passage = "Must be filtered"
            })
        };
        var responseBody = JsonSerializer.Serialize(new { Response = new { Pages = pages } });
        string? requestUri = null;
        string? authorization = null;
        string? requestBody = null;
        HttpMethod? requestMethod = null;
        string? mediaType = null;
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            requestUri = request.RequestUri?.ToString();
            requestMethod = request.Method;
            authorization = request.Headers.Authorization?.ToString();
            mediaType = request.Content?.Headers.ContentType?.MediaType;
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse(responseBody);
        });
        using var client = new HttpClient(handler);
        var adapter = Assert.IsType<YuanbaoSearchAdapter>(SearchAdapterFactory.Create(
            new SearchProviderConfig("yuanbao", "腾讯元宝搜索", SearchProviderKind.Yuanbao, "https://api.wsa.cloud.tencent.com/SearchPro"),
            "test-service-key",
            client));

        var result = await adapter.SearchAsync(new SearchQuery(
            "Yuanbao search",
            MaxResults: 1,
            TimeRange: "week",
            IncludeDomains: ["example.com"]));

        Assert.Equal(HttpMethod.Post, requestMethod);
        Assert.Equal("https://api.wsa.cloud.tencent.com/SearchPro", requestUri);
        Assert.Equal("Bearer test-service-key", authorization);
        Assert.Equal("application/json", mediaType);
        using var sentBody = JsonDocument.Parse(requestBody!);
        Assert.Equal("Yuanbao search", sentBody.RootElement.GetProperty("Query").GetString());
        Assert.Equal("d7", sentBody.RootElement.GetProperty("Freshness").GetString());
        Assert.Equal("example.com", sentBody.RootElement.GetProperty("Site").GetString());

        Assert.Equal("元宝搜索", result.UpstreamProviderName);
        var item = Assert.Single(result.Results);
        Assert.Equal("First result", item.Title);
        Assert.Equal("https://example.com/first", item.Url);
        Assert.Equal("Dynamic summary", item.Snippet);
        Assert.Equal(0.92, item.Score);
        Assert.Equal(new DateTimeOffset(2026, 10, 29, 0, 0, 0, TimeSpan.Zero), item.PublishedDate);
    }

    [Fact]
    public async Task SearchAsync_MapsExcludeDomainsAndDateFreshness()
    {
        var pages = new[]
        {
            JsonSerializer.Serialize(new { title = "Blocked", url = "https://spam.example/page", passage = "blocked" }),
            JsonSerializer.Serialize(new { title = "Allowed", url = "https://news.example/page", passage = "allowed" })
        };
        var responseBody = JsonSerializer.Serialize(new { Response = new { Pages = pages } });
        string? requestBody = null;
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse(responseBody);
        });
        using var client = new HttpClient(handler);
        var adapter = new YuanbaoSearchAdapter("yuanbao", "test-key", null, client);

        var result = await adapter.SearchAsync(new SearchQuery(
            "recent query",
            TimeRange: "2026-10-28,2026-10-30",
            ExcludeDomains: ["spam.example"]));

        using var sentBody = JsonDocument.Parse(requestBody!);
        Assert.Equal("2026-10-28,2026-10-30", sentBody.RootElement.GetProperty("Freshness").GetString());
        Assert.Equal("exclude:spam.example", sentBody.RootElement.GetProperty("Site").GetString());
        var item = Assert.Single(result.Results);
        Assert.Equal("Allowed", item.Title);
    }

    [Fact]
    public async Task SearchAsync_ThrowsForUnsuccessfulUpstreamStatus()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(string.Empty)
        }));
        using var client = new HttpClient(handler);
        var adapter = new YuanbaoSearchAdapter("yuanbao", "test-key", null, client);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => adapter.SearchAsync(new SearchQuery("query")));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Contains("HTTP 401", error.Message);
    }

    private static HttpResponseMessage JsonResponse(string content)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return send(request, cancellationToken);
        }
    }
}
