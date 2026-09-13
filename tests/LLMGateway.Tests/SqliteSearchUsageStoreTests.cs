using LLMGateway.Core.Search;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class SqliteSearchUsageStoreTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    private async Task<SqliteSearchUsageStore> CreateStoreAsync()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        return new SqliteSearchUsageStore(directories);
    }

    [Fact]
    public async Task Records_and_groups_search_request_metadata()
    {
        var store = await CreateStoreAsync();
        var now = DateTimeOffset.UtcNow;
        await store.RecordAsync(new SearchRequestRecord(now, SearchRequestChannel.Http, "p1", "搜索源一", SearchRequestStatus.Succeeded, 120, 5));
        await store.RecordAsync(new SearchRequestRecord(now.AddMinutes(1), SearchRequestChannel.Mcp, "p1", "搜索源一", SearchRequestStatus.Failed, 300, 0));
        await store.RecordAsync(new SearchRequestRecord(now.AddMinutes(2), SearchRequestChannel.Messages, "p2", "搜索源二", SearchRequestStatus.EmptyResults, 200, 0));

        var (summary, groups) = await store.GetSnapshotAsync(SearchRequestGroupBy.Provider, now.AddMinutes(-1));

        Assert.Equal(3, summary.RequestCount);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(1, summary.EmptyCount);
        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(5, summary.TotalResultCount);
        Assert.Equal(2d / 3d, summary.SuccessRate, 6);
        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, group => group.Key == "p1" && group.ProviderName == "搜索源一");
        Assert.Contains(groups, group => group.Key == "p2" && group.ProviderName == "搜索源二");
    }

    [Fact]
    public async Task Stores_no_query_text_and_filters_by_start_time()
    {
        var store = await CreateStoreAsync();
        var now = DateTimeOffset.UtcNow;
        await store.RecordAsync(new SearchRequestRecord(now.AddHours(-2), SearchRequestChannel.Http, "p1", "搜索源", SearchRequestStatus.Succeeded, 100, 1));
        await store.RecordAsync(new SearchRequestRecord(now, SearchRequestChannel.Http, "p1", "搜索源", SearchRequestStatus.Succeeded, 150, 2));

        var records = await store.GetRecordsAsync(now.AddHours(-1));

        var record = Assert.Single(records);
        Assert.Equal(now.Date, record.StartedAtUtc.Date);
        Assert.Equal(2, record.ResultCount);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结果。
        }
    }
}
