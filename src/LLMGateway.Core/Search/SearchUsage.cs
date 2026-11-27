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

/// <summary>增量累加搜索汇总指标。</summary>
public sealed class SearchRequestSummaryAccumulator
{
    private readonly DateTimeOffset? _from;
    private int _requestCount;
    private int _succeededCount;
    private int _emptyCount;
    private int _failedCount;
    private int _totalResultCount;
    private double _elapsedSum;
    private int _elapsedCount;

    public SearchRequestSummaryAccumulator(DateTimeOffset? from = null)
    {
        _from = from;
    }

    public void Add(SearchRequestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (_from is { } from && record.StartedAtUtc < from)
        {
            return;
        }

        _requestCount++;
        switch (record.Status)
        {
            case SearchRequestStatus.Succeeded:
                _succeededCount++;
                break;
            case SearchRequestStatus.EmptyResults:
                _emptyCount++;
                break;
            case SearchRequestStatus.Failed:
                _failedCount++;
                break;
        }

        _totalResultCount += record.ResultCount;
        if (record.ElapsedMilliseconds >= 0)
        {
            _elapsedSum += record.ElapsedMilliseconds;
            _elapsedCount++;
        }
    }

    public SearchRequestSummary Build()
        => new(
            _requestCount,
            _succeededCount,
            _emptyCount,
            _failedCount,
            _totalResultCount,
            _elapsedCount == 0 ? null : _elapsedSum / _elapsedCount);
}

/// <summary>增量累加搜索分组指标。</summary>
public sealed class SearchRequestGroupAccumulator
{
    private readonly SearchRequestGroupBy _groupBy;
    private readonly DateTimeOffset? _from;
    private readonly TimeZoneInfo _timeZone;
    private readonly Dictionary<string, GroupEntry> _groups;

    private sealed class GroupEntry
    {
        public string Name { get; set; } = string.Empty;
        public SearchRequestSummaryAccumulator Accumulator { get; } = new();
    }

    public SearchRequestGroupAccumulator(SearchRequestGroupBy groupBy, DateTimeOffset? from = null)
        : this(groupBy, from, TimeZoneInfo.Utc)
    {
    }

    public SearchRequestGroupAccumulator(SearchRequestGroupBy groupBy, DateTimeOffset? from, TimeZoneInfo timeZone)
    {
        _groupBy = groupBy;
        _from = from;
        _timeZone = timeZone ?? throw new ArgumentNullException(nameof(timeZone));
        _groups = groupBy == SearchRequestGroupBy.Provider
            ? new Dictionary<string, GroupEntry>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, GroupEntry>(StringComparer.Ordinal);
    }

    public void Add(SearchRequestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (_from is { } from && record.StartedAtUtc < from)
        {
            return;
        }

        var key = _groupBy switch
        {
            SearchRequestGroupBy.Provider => record.ProviderId ?? string.Empty,
            _ => TimeZoneInfo.ConvertTime(record.StartedAtUtc, _timeZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };

        if (!_groups.TryGetValue(key, out var entry))
        {
            entry = new GroupEntry
            {
                Name = _groupBy == SearchRequestGroupBy.Provider
                    ? (string.IsNullOrWhiteSpace(record.ProviderName) ? key : record.ProviderName)
                    : string.Empty
            };
            _groups.Add(key, entry);
        }

        entry.Accumulator.Add(record);
    }

    public IReadOnlyList<SearchRequestGroup> Build()
        => _groups
            .Select(pair => new SearchRequestGroup(pair.Key, pair.Value.Name, pair.Value.Accumulator.Build()))
            .ToArray();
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
        var accumulator = new SearchRequestSummaryAccumulator();
        foreach (var record in records)
        {
            accumulator.Add(record);
        }
        return accumulator.Build();
    }

    public static IReadOnlyList<SearchRequestGroup> Group(
        IEnumerable<SearchRequestRecord> records,
        SearchRequestGroupBy groupBy,
        DateTimeOffset? from = null)
    {
        var accumulator = new SearchRequestGroupAccumulator(groupBy, from);
        foreach (var record in records)
        {
            accumulator.Add(record);
        }
        return accumulator.Build();
    }
}
