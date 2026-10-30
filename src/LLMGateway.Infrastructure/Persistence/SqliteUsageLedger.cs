using LLMGateway.Core;
using LLMGateway.Core.Usage;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// SQLite-backed usage ledger. Metadata only: prompt and response bodies are
/// never persisted. Database migrations are owned by
/// <see cref="SqliteGatewayConfigurationRepository.InitializeAsync"/>, so this
/// type never calls MigrateAsync itself.
/// </summary>
public sealed class SqliteUsageLedger : IUsageLedger
{
    private const int MaximumRecords = 10_000;
    private readonly DbContextOptions<GatewayDbContext> _options;
    private readonly Action? _recordsRead;

    public SqliteUsageLedger(IDataDirectoryProvider dataDirectories)
        : this(dataDirectories, recordsRead: null)
    {
    }

    /// <summary>Optional read observer keeps single-read aggregation behavior directly testable.</summary>
    internal SqliteUsageLedger(IDataDirectoryProvider dataDirectories, Action? recordsRead)
    {
        ArgumentNullException.ThrowIfNull(dataDirectories);
        var databasePath = dataDirectories.GetFilePath("gateway.db");
        _options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite($"Data Source={databasePath}").Options;
        _recordsRead = recordsRead;
    }

    public async Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var requestRow = await db.LogicalRequests.FindAsync([record.RequestId], cancellationToken).ConfigureAwait(false);
        if (requestRow is null)
        {
            requestRow = new LogicalRequestRow { Id = record.RequestId, CreatedAtUtc = DateTime.UtcNow };
            db.LogicalRequests.Add(requestRow);
        }

        requestRow.StartedAtUtc = record.StartedAt.UtcDateTime;
        requestRow.PublicModelId = record.PublicModelId;
        requestRow.IsStreaming = record.IsStreaming;
        requestRow.FinalStatus = record.FinalStatus.ToString();
        requestRow.FinalStatusCode = record.FinalStatusCode;
        requestRow.DurationMilliseconds = record.DurationMilliseconds;

        await db.UpstreamAttempts
            .Where(row => row.LogicalRequestId == record.RequestId)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        var attemptRows = record.Attempts.Select((attempt, index) => ToAttemptRow(record.RequestId, attempt, index)).ToArray();
        db.UpstreamAttempts.AddRange(attemptRows);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<UsageSummary> GetSummaryAsync(
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
    {
        var records = await ReadRecordsAsync(from, null, cancellationToken).ConfigureAwait(false);
        return UsageAggregator.Summarize(records, from, providerId, providerModelId);
    }

    /// <summary>Reads the home summary and performance snapshot from one record set.</summary>
    public async Task<UsageHomeSnapshot> GetHomeSnapshotAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
    {
        var records = await ReadRecordsAsync(from, null, cancellationToken).ConfigureAwait(false);
        return new UsageHomeSnapshot(
            UsageAggregator.Summarize(records, from),
            UsagePerformanceAggregator.Aggregate(records));
    }

    public async Task<IReadOnlyList<UsageGroup>> GetGroupsAsync(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
    {
        var records = await ReadRecordsAsync(from, null, cancellationToken).ConfigureAwait(false);
        return UsageAggregator.Group(records, groupBy, from, providerId, providerModelId);
    }

    /// <summary>
    /// 汇总与分组共用一次数据库读取，避免同窗口被全量扫描两遍
    /// （旧实现中 GetSummaryAsync 与 GetGroupsAsync 各自 ReadRecordsAsync）。
    /// </summary>
    public async Task<(UsageSummary Summary, IReadOnlyList<UsageGroup> Groups)> GetUsageSnapshotAsync(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
    {
        var records = await ReadRecordsAsync(from, null, cancellationToken).ConfigureAwait(false);
        var summary = UsageAggregator.Summarize(records, from, providerId, providerModelId);
        var groups = UsageAggregator.Group(records, groupBy, from, providerId, providerModelId);
        return (summary, groups);
    }

    /// <summary>Reads recent usage attempts once and groups performance by provider and provider model.</summary>
    public async Task<UsagePerformanceSnapshot> GetPerformanceSnapshotAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
    {
        var records = await ReadRecordsAsync(from, null, cancellationToken).ConfigureAwait(false);
        return UsagePerformanceAggregator.Aggregate(records);
    }

    /// <summary>Reads the full twelve-hour sidebar window once and aggregates cost and performance.</summary>
    public async Task<SidebarCostSnapshot> GetSidebarCostSnapshotAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var until = now.ToUniversalTime();
        var from = until.AddHours(-12);
        var records = await ReadRecordsAsync(
            from,
            maximum: null,
            cancellationToken: cancellationToken,
            until: until).ConfigureAwait(false);
        return SidebarCostAggregator.Aggregate(records, until);
    }

    public Task<IReadOnlyList<UsageRecord>> GetRecentAsync(int maximum = 100, CancellationToken cancellationToken = default)
    {
        ValidateMaximum(maximum);
        return ReadRecordsAsync(from: null, maximum, cancellationToken);
    }

    /// <summary>
    /// 带起始时间的最近记录：先在 SQL 内按 StartedAtUtc 过滤窗口再取上限，
    /// 供竞争统计等「只关心当前统计范围」的场景使用，避免拉取全部历史。
    /// </summary>
    public Task<IReadOnlyList<UsageRecord>> GetRecentAsync(int maximum, DateTimeOffset? from, CancellationToken cancellationToken = default)
    {
        ValidateMaximum(maximum);
        return ReadRecordsAsync(from, maximum, cancellationToken);
    }

    private static void ValidateMaximum(int maximum)
    {
        if (maximum is < 1 or > MaximumRecords)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }
    }

    private async Task<IReadOnlyList<UsageRecord>> ReadRecordsAsync(
        DateTimeOffset? from,
        int? maximum,
        CancellationToken cancellationToken,
        DateTimeOffset? until = null)
    {
        _recordsRead?.Invoke();
        await using var db = new GatewayDbContext(_options);
        var requestQuery = db.LogicalRequests.AsNoTracking();
        if (from is { } fromValue)
        {
            requestQuery = requestQuery.Where(row => row.StartedAtUtc >= fromValue.UtcDateTime);
        }

        if (until is { } untilValue)
        {
            requestQuery = requestQuery.Where(row => row.StartedAtUtc < untilValue.UtcDateTime);
        }

        // 最近 N 条按时间倒序截取；汇总/分组按时间正序全量读取，保持既有语义。
        requestQuery = maximum is { } cap
            ? requestQuery.OrderByDescending(row => row.StartedAtUtc).Take(cap)
            : requestQuery.OrderBy(row => row.StartedAtUtc);

        var requestRows = await requestQuery.ToListAsync(cancellationToken).ConfigureAwait(false);
        if (requestRows.Count == 0)
        {
            return [];
        }

        // 分批 IN 查询：请求量增长后单个 IN 子句可能超过 SQLite 变量数上限
        // （SQLITE_MAX_VARIABLE_NUMBER），分批取回且不改变语义。
        var attemptRows = new List<UpstreamAttemptRow>();
        foreach (var chunk in requestRows.Select(static row => row.Id).Chunk(900))
        {
            var attempts = await db.UpstreamAttempts
                .AsNoTracking()
                .Where(row => chunk.Contains(row.LogicalRequestId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            attemptRows.AddRange(attempts);
        }

        return AssembleRecords(requestRows, attemptRows);
    }

    private static IReadOnlyList<UsageRecord> AssembleRecords(
        IReadOnlyList<LogicalRequestRow> requestRows,
        IReadOnlyList<UpstreamAttemptRow> attemptRows)
    {
        var attemptsByRequest = attemptRows
            .GroupBy(static row => row.LogicalRequestId)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);
        return requestRows
            .Select(row => new UsageRecord(
                row.Id,
                new DateTimeOffset(row.StartedAtUtc, TimeSpan.Zero),
                row.PublicModelId,
                row.IsStreaming,
                row.FinalStatusCode,
                row.DurationMilliseconds,
                attemptsByRequest.TryGetValue(row.Id, out var attempts)
                    ? attempts.Select(ToAttempt).ToArray()
                    : [],
                ParseStatus(row.FinalStatus)))
            .ToArray();
    }

    private static UsageAttempt ToAttempt(UpstreamAttemptRow row)
        => new(
            row.ProviderId,
            row.ProviderModelId,
            row.UpstreamModelId,
            row.StatusCode,
            row.IsWinner,
            row.WasCancelled,
            new UsageTokens(
                row.InputTokens,
                row.CachedReadTokens,
                row.CacheWriteTokens,
                row.OutputTokens,
                row.ReasoningTokens,
                row.TotalTokens),
            row.TimeToFirstMeaningfulOutputMilliseconds,
            row.DurationMilliseconds,
            row.CalculatedCost,
            new UsagePriceSnapshot(
                row.InputPricePerMillionTokens,
                row.CachedReadPricePerMillionTokens,
                row.CacheWritePricePerMillionTokens,
                row.OutputPricePerMillionTokens,
                row.Currency),
            row.CostSource,
            row.PoolStage,
            row.FailureReason,
            row.OAuthAccountScopeKey);

    private static UpstreamAttemptRow ToAttemptRow(string logicalRequestId, UsageAttempt attempt, int index)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            LogicalRequestId = logicalRequestId,
            ProviderId = attempt.ProviderId,
            ProviderModelId = attempt.ProviderModelId,
            UpstreamModelId = attempt.UpstreamModelId,
            Status = attempt.WasCancelled ? "Cancelled" : attempt.IsWinner ? "Succeeded" : "Failed",
            AttemptNumber = checked(index + 1),
            StatusCode = attempt.StatusCode,
            IsWinner = attempt.IsWinner,
            WasCancelled = attempt.WasCancelled,
            InputTokens = attempt.Tokens.InputTokens,
            CachedReadTokens = attempt.Tokens.CachedReadTokens,
            CacheWriteTokens = attempt.Tokens.CacheWriteTokens,
            OutputTokens = attempt.Tokens.OutputTokens,
            ReasoningTokens = attempt.Tokens.ReasoningTokens,
            TotalTokens = attempt.Tokens.TotalTokens,
            TimeToFirstMeaningfulOutputMilliseconds = attempt.TimeToFirstMeaningfulOutputMilliseconds,
            DurationMilliseconds = attempt.DurationMilliseconds,
            InputPricePerMillionTokens = attempt.PriceSnapshot?.InputPerMillionTokens,
            CachedReadPricePerMillionTokens = attempt.PriceSnapshot?.CachedReadPerMillionTokens,
            CacheWritePricePerMillionTokens = attempt.PriceSnapshot?.CacheWritePerMillionTokens,
            OutputPricePerMillionTokens = attempt.PriceSnapshot?.OutputPerMillionTokens,
            Currency = attempt.PriceSnapshot?.Currency,
            CalculatedCost = attempt.EstimatedCost,
            CostSource = attempt.CostSource,
            PoolStage = attempt.PoolStage,
            FailureReason = attempt.FailureReason,
            OAuthAccountScopeKey = attempt.OAuthAccountScopeKey
        };

    private static LogicalRequestStatus ParseStatus(string value)
        => Enum.TryParse<LogicalRequestStatus>(value, ignoreCase: true, out var status) ? status : LogicalRequestStatus.Failed;
}
