using LLMGateway.Core.Search;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>SQLite 搜索请求元数据账本；不保存查询词正文。</summary>
public sealed class SqliteSearchUsageStore : ISearchUsageStore
{
    private readonly DbContextOptions<GatewayDbContext> _options;

    public SqliteSearchUsageStore(IDataDirectoryProvider dataDirectories)
    {
        ArgumentNullException.ThrowIfNull(dataDirectories);
        var databasePath = dataDirectories.GetFilePath("gateway.db");
        _options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
    }

    public async Task RecordAsync(SearchRequestRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var db = new GatewayDbContext(_options);
        db.SearchRequests.Add(new SearchRequestRow
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAtUtc = record.StartedAtUtc.UtcDateTime,
            Channel = record.Channel.ToString(),
            ProviderId = record.ProviderId ?? string.Empty,
            ProviderName = record.ProviderName ?? string.Empty,
            Status = record.Status.ToString(),
            ElapsedMilliseconds = Math.Max(0L, record.ElapsedMilliseconds),
            ResultCount = Math.Max(0, record.ResultCount)
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchRequestRecord>> GetRecordsAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        var query = db.SearchRequests.AsNoTracking();
        if (from is { } start)
        {
            query = query.Where(row => row.StartedAtUtc >= start.UtcDateTime);
        }

        var rows = await query
            .OrderByDescending(row => row.StartedAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToRecord).ToArray();
    }

    public Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSnapshotAsync(
        SearchRequestGroupBy groupBy,
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
        => GetSnapshotAsync(groupBy, from, null, TimeZoneInfo.Utc, cancellationToken);

    public Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSnapshotAsync(
        SearchRequestGroupBy groupBy,
        DateTimeOffset? from,
        DateTimeOffset? until,
        CancellationToken cancellationToken = default)
        => GetSnapshotAsync(groupBy, from, until, TimeZoneInfo.Utc, cancellationToken);

    public async Task<(SearchRequestSummary Summary, IReadOnlyList<SearchRequestGroup> Groups)> GetSnapshotAsync(
        SearchRequestGroupBy groupBy,
        DateTimeOffset? from,
        DateTimeOffset? until,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        await using var db = new GatewayDbContext(_options);
        var query = db.SearchRequests.AsNoTracking();
        if (from is { } start)
        {
            query = query.Where(row => row.StartedAtUtc >= start.UtcDateTime);
        }

        if (until is { } end)
        {
            query = query.Where(row => row.StartedAtUtc < end.UtcDateTime);
        }

        var summaryAccumulator = new SearchRequestSummaryAccumulator(from);
        var groupAccumulator = new SearchRequestGroupAccumulator(groupBy, from, timeZone);

        await foreach (var row in query.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            var record = ToRecord(row);
            summaryAccumulator.Add(record);
            groupAccumulator.Add(record);
        }

        return (summaryAccumulator.Build(), groupAccumulator.Build());
    }

    private static SearchRequestRecord ToRecord(SearchRequestRow row)
        => new(
            new DateTimeOffset(row.StartedAtUtc.Ticks, TimeSpan.Zero),
            ParseChannel(row.Channel),
            row.ProviderId,
            row.ProviderName,
            ParseStatus(row.Status),
            row.ElapsedMilliseconds,
            row.ResultCount);

    private static SearchRequestChannel ParseChannel(string value)
        => Enum.TryParse<SearchRequestChannel>(value, ignoreCase: true, out var channel)
            ? channel
            : SearchRequestChannel.Http;

    private static SearchRequestStatus ParseStatus(string value)
        => Enum.TryParse<SearchRequestStatus>(value, ignoreCase: true, out var status)
            ? status
            : SearchRequestStatus.Failed;
}
