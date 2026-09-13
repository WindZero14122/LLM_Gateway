using System.Globalization;

namespace LLMGateway.Core.Search;

/// <summary>搜索请求从哪个网关入口经过。</summary>
public enum SearchRequestChannel
{
    Http = 0,
    Messages = 1,
    Mcp = 2
}

/// <summary>搜索请求的最终状态：有结果 / 成功但空 / 失败。</summary>
public enum SearchRequestStatus
{
    Succeeded = 0,
    EmptyResults = 1,
    Failed = 2
}

/// <summary>搜索请求分组维度。</summary>
public enum SearchRequestGroupBy
{
    Day = 0,
    Provider = 1
}

/// <summary>
/// 一条经过网关的搜索执行记录（元数据，不含查询词正文）。
/// 查询词按隐私约定不落库；只记录入口、命中的搜索供应商、状态、耗时与结果数。
/// </summary>
public sealed record SearchRequestRecord(
    DateTimeOffset StartedAtUtc,
    SearchRequestChannel Channel,
    string ProviderId,
    string ProviderName,
    SearchRequestStatus Status,
    long ElapsedMilliseconds,
    int ResultCount);

/// <summary>搜索请求汇总：请求数、成功/空/失败计数、结果数合计与平均耗时。</summary>
public sealed record SearchRequestSummary(
    int RequestCount,
    int SucceededCount,
    int EmptyCount,
    int FailedCount,
    int TotalResultCount,
    double? AverageElapsedMilliseconds)
{
    /// <summary>把搜索视为成功可用的请求占比（成功 + 空结果均算上游可用）。失败才不算成功。</summary>
    public double SuccessRate => RequestCount == 0 ? 0d : (double)(SucceededCount + EmptyCount) / RequestCount;
}

/// <summary>搜索请求分组结果。</summary>
public sealed record SearchRequestGroup(
    string Key,
    string ProviderName,
    SearchRequestSummary Summary);

/// <summary>
/// 搜索请求账本读取契约。元数据存储，不含查询词正文。
/// </summary>
public interface ISearchUsageStore
{
    Task RecordAsync(SearchRequestRecord record, CancellationToken cancellationToken = default);

    /// <summary>返回时间范围（含首项）之后的记录；from 为 null 表示全部。</summary>
    Task<IReadOnlyList<SearchRequestRecord>> GetRecordsAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default);

    /// <summary>汇总与分组一次读取（仿 LLM 使用统计的共用读取）。</summary>
    Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSnapshotAsync(
        SearchRequestGroupBy groupBy,
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default);
}

/// <summary>纯聚合逻辑：时间范围过滤 + 分组 + 汇总。所有字段只累加已知值，不从零伪造。</summary>
public static class SearchUsageAggregator
{
    public static IReadOnlyList<SearchRequestRecord> Filter(
        IEnumerable<SearchRequestRecord> records,
        DateTimeOffset? from)
        => from is null
            ? records.ToArray()
            : records.Where(record => record.StartedAtUtc >= from.Value).ToArray();

    public static SearchRequestSummary Summarize(IEnumerable<SearchRequestRecord> records)
    {
        var items = records.ToArray();
        var elapsed = items
            .Where(static item => item.ElapsedMilliseconds >= 0)
            .Select(static item => (double)item.ElapsedMilliseconds)
            .ToArray();
        return new SearchRequestSummary(
            items.Length,
            items.Count(static item => item.Status == SearchRequestStatus.Succeeded),
            items.Count(static item => item.Status == SearchRequestStatus.EmptyResults),
            items.Count(static item => item.Status == SearchRequestStatus.Failed),
            items.Sum(static item => item.ResultCount),
            elapsed.Length == 0 ? null : elapsed.Average());
    }

    public static IReadOnlyList<SearchRequestGroup> Group(
        IEnumerable<SearchRequestRecord> records,
        SearchRequestGroupBy groupBy,
        DateTimeOffset? from = null)
    {
        var items = Filter(records, from);
        return groupBy switch
        {
            SearchRequestGroupBy.Provider => items
                .GroupBy(static item => item.ProviderId, StringComparer.OrdinalIgnoreCase)
                .Select(group => new SearchRequestGroup(
                    group.Key,
                    string.IsNullOrWhiteSpace(group.First().ProviderName) ? group.Key : group.First().ProviderName,
                    Summarize(group)))
                .ToArray(),
            _ => items
                .GroupBy(static item => item.StartedAtUtc.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparer.Ordinal)
                .Select(group => new SearchRequestGroup(
                    group.Key,
                    string.Empty,
                    Summarize(group)))
                .ToArray()
        };
    }
}
