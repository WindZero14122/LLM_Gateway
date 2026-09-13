using System.Net;
using LLMGateway.Core.Search;
using LLMGateway.Server.Search;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class SearchExecutionServiceUsageTests
{
    [Fact]
    public async Task Successful_search_records_provider_result_count_and_channel()
    {
        var store = new CapturingSearchUsageStore();
        var service = CreateService(store, HttpStatusCode.OK,
            """{"results":[{"title":"Result","url":"https://example.test/","content":"snippet"}]}""");

        var response = await service.ExecuteSearchAsync(
            new SearchQuery("sensitive user query"),
            channel: SearchRequestChannel.Mcp);

        Assert.Single(response.Results);
        var record = Assert.Single(store.Records);
        Assert.Equal(SearchRequestChannel.Mcp, record.Channel);
        Assert.Equal("search-p1", record.ProviderId);
        Assert.Equal("测试搜索源", record.ProviderName);
        Assert.Equal(SearchRequestStatus.Succeeded, record.Status);
        Assert.Equal(1, record.ResultCount);
        // SearchRequestRecord 故意没有 Query 字段：查询词不会落入使用统计账本。
    }

    [Fact]
    public async Task Failed_search_is_recorded_without_provider_or_query()
    {
        var store = new CapturingSearchUsageStore();
        var service = CreateService(store, HttpStatusCode.BadGateway, "upstream failed");

        await Assert.ThrowsAsync<HttpRequestException>(() => service.ExecuteSearchAsync(new SearchQuery("private query")));

        var record = Assert.Single(store.Records);
        Assert.Equal(SearchRequestChannel.Http, record.Channel);
        Assert.Equal(SearchRequestStatus.Failed, record.Status);
        Assert.Equal(string.Empty, record.ProviderId);
        Assert.Equal("失败/未知", record.ProviderName);
        Assert.Equal(0, record.ResultCount);
    }

    private static SearchExecutionService CreateService(
        CapturingSearchUsageStore store,
        HttpStatusCode statusCode,
        string responseBody)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(responseBody)
        });
        var service = new SearchExecutionService(
            new SearchQuotaManager(),
            new StubHttpClientFactory(handler),
            NullLogger<SearchExecutionService>.Instance,
            store);
        service.UpdateConfiguration(
        [
            new SearchProviderConfig(
                "search-p1",
                "测试搜索源",
                SearchProviderKind.SearXNG,
                "https://search.example.test/search",
                Enabled: true)
        ],
        new Dictionary<string, string?>(),
        SearchRoutingStrategy.PriorityFailover);
        return service;
    }

    private sealed class CapturingSearchUsageStore : ISearchUsageStore
    {
        public List<SearchRequestRecord> Records { get; } = [];

        public Task RecordAsync(SearchRequestRecord record, CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SearchRequestRecord>> GetRecordsAsync(DateTimeOffset? from = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SearchRequestRecord>>(Records);

        public Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSnapshotAsync(
            SearchRequestGroupBy groupBy,
            DateTimeOffset? from = null,
            CancellationToken cancellationToken = default)
        {
            var filtered = SearchUsageAggregator.Filter(Records, from);
            return Task.FromResult((SearchUsageAggregator.Summarize(filtered), SearchUsageAggregator.Group(filtered, groupBy)));
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
