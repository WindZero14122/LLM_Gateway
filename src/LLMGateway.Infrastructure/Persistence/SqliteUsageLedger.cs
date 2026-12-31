using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Core.Usage;
using Microsoft.Data.Sqlite;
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
    private const int MaximumIndexedUsageYearSpan = 32;
    private const long MaximumTimeZoneOffsetTicks = 14L * TimeSpan.TicksPerHour;
    private static readonly long MaximumDateTimeTicksExclusive = DateTime.MaxValue.Ticks + 1L;
    private readonly DbContextOptions<GatewayDbContext> _options;
    private readonly DbContextOptions<GatewayDbContext> _writeOptions;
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
        var readConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath
        }.ToString();
        var writeConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            DefaultTimeout = 2
        }.ToString();
        _options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(readConnectionString).Options;
        _writeOptions = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(writeConnectionString).Options;
        _recordsRead = recordsRead;
    }

    public Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return RecordBatchAsync([record], cancellationToken);
    }

    /// <summary>Persists a batch of logical requests and their attempts in one transaction.</summary>
    public async Task RecordBatchAsync(
        IReadOnlyList<UsageRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        // Re-recording a RequestId replaces the logical row and all attempts. Keep
        // the latest occurrence if one channel batch contains that ID more than once.
        var latestByRequestId = new Dictionary<string, UsageRecord>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            latestByRequestId[record.RequestId] = record;
        }

        await PersistBatchOnceAsync(latestByRequestId.Values.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistBatchOnceAsync(
        IReadOnlyList<UsageRecord> records,
        CancellationToken cancellationToken)
    {
        var requestIds = records.Select(static record => record.RequestId).ToArray();
        await using var db = new GatewayDbContext(_writeOptions);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var requestRows = await db.LogicalRequests
            .Where(row => requestIds.Contains(row.Id))
            .ToDictionaryAsync(static row => row.Id, StringComparer.Ordinal, cancellationToken)
            .ConfigureAwait(false);
        foreach (var record in records)
        {
            if (!requestRows.TryGetValue(record.RequestId, out var requestRow))
            {
                requestRow = new LogicalRequestRow
                {
                    Id = record.RequestId,
                    CreatedAtUtc = DateTime.UtcNow
                };
                db.LogicalRequests.Add(requestRow);
                requestRows.Add(record.RequestId, requestRow);
            }

            requestRow.StartedAtUtc = record.StartedAt.UtcDateTime;
            requestRow.FinishedAtUtc = (record.FinishedAt ?? DateTimeOffset.UtcNow).UtcDateTime;
            requestRow.PublicModelId = record.PublicModelId;
            requestRow.IsStreaming = record.IsStreaming;
            requestRow.FinalStatus = record.FinalStatus.ToString();
            requestRow.FinalStatusCode = record.FinalStatusCode;
            requestRow.DurationMilliseconds = record.DurationMilliseconds;
        }

        await db.UpstreamAttempts
            .Where(row => requestIds.Contains(row.LogicalRequestId))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        var attemptRows = records
            .SelectMany(record => record.Attempts.Select((attempt, index) =>
                ToAttemptRow(record.RequestId, attempt, index)))
            .ToArray();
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
        var accumulator = new UsageSummaryAccumulator(from, providerId, providerModelId);
        await StreamRecordsAsync(from, null, accumulator.Add, cancellationToken).ConfigureAwait(false);
        return accumulator.Build();
    }

    /// <summary>Reads the home summary and performance snapshot from one record set.</summary>
    public async Task<UsageHomeSnapshot> GetHomeSnapshotAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
    {
        var summaryAccumulator = new UsageSummaryAccumulator(from);
        var performanceAccumulator = new UsagePerformanceAccumulator();
        await StreamRecordsAsync(from, null, record =>
        {
            summaryAccumulator.Add(record);
            performanceAccumulator.Add(record);
        }, cancellationToken).ConfigureAwait(false);

        return new UsageHomeSnapshot(
            summaryAccumulator.Build(),
            performanceAccumulator.Build());
    }

    public async Task<IReadOnlyList<UsageGroup>> GetGroupsAsync(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
    {
        var accumulator = new UsageGroupAccumulator(groupBy, from, providerId, providerModelId);
        await StreamRecordsAsync(from, null, accumulator.Add, cancellationToken).ConfigureAwait(false);
        return accumulator.Build();
    }

    /// <summary>
    /// 汇总与分组共用一次数据库读取，避免同窗口被全量扫描两遍。
    /// 流式累加，不将全部记录物化到内存。
    /// </summary>
    public async Task<(UsageSummary Summary, IReadOnlyList<UsageGroup> Groups)> GetUsageSnapshotAsync(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
    {
        var summaryAccumulator = new UsageSummaryAccumulator(from, providerId, providerModelId);
        var groupAccumulator = new UsageGroupAccumulator(groupBy, from, providerId, providerModelId);
        await StreamRecordsAsync(from, null, record =>
        {
            summaryAccumulator.Add(record);
            groupAccumulator.Add(record);
        }, cancellationToken).ConfigureAwait(false);

        return (summaryAccumulator.Build(), groupAccumulator.Build());
    }

    public Task<UsageAnalyticsSnapshot> GetUsageAnalyticsSnapshotAsync(
        DateTimeOffset? from,
        DateTimeOffset until,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken = default)
        => GetUsageAnalyticsSnapshotAsync(from, until, timeZone, UsageTrendGranularity.All, cancellationToken);

    public async Task<UsageAnalyticsSnapshot> GetUsageAnalyticsSnapshotAsync(
        DateTimeOffset? from,
        DateTimeOffset until,
        TimeZoneInfo timeZone,
        UsageTrendGranularity trendGranularity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        var accumulator = new UsageAnalyticsAccumulator(from, until, timeZone, trendGranularity);
        await StreamRecordsAsync(from, until, accumulator.Add, cancellationToken).ConfigureAwait(false);
        return accumulator.Build();
    }

    public async Task<IReadOnlyList<UsageHeatmapDay>> GetHeatmapSnapshotAsync(
        int year,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        var startDate = new DateOnly(year, 1, 1);
        var endDate = new DateOnly(year + 1, 1, 1);
        var from = UsageLocalTime.StartOfDateUtc(startDate, timeZone);
        var until = UsageLocalTime.StartOfDateUtc(endDate, timeZone);
        var accumulator = new UsageHeatmapAccumulator(year, timeZone);
        await StreamRecordsAsync(from, until, accumulator.Add, cancellationToken).ConfigureAwait(false);
        return accumulator.Build();
    }

    public async Task<IReadOnlyList<int>> GetUsageYearsAsync(
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        await using var db = new GatewayDbContext(_options);
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        await using var snapshot = await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var requests = db.LogicalRequests.AsNoTracking();
        var firstUtc = await requests
            .OrderBy(static row => row.StartedAtUtc)
            .Select(static row => (DateTime?)row.StartedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (firstUtc is null)
        {
            return [];
        }

        var lastUtc = await requests
            .OrderByDescending(static row => row.StartedAtUtc)
            .Select(static row => (DateTime?)row.StartedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (lastUtc is null)
        {
            return [];
        }

        var firstYear = Math.Max(1, firstUtc.Value.Year - 1);
        var lastYear = Math.Min(DateTime.MaxValue.Year, lastUtc.Value.Year + 1);
        if (lastYear - firstYear + 1 > MaximumIndexedUsageYearSpan)
        {
            // Avoid issuing thousands of seeks for unusually wide historical ranges.
            return await ScanUsageYearsAsync(db, timeZone, cancellationToken).ConfigureAwait(false);
        }

        var years = new List<int>();
        for (var year = firstYear; year <= lastYear; year++)
        {
            if (await HasUsageInLocalYearAsync(db, year, timeZone, cancellationToken).ConfigureAwait(false))
            {
                years.Add(year);
            }
        }

        years.Reverse();
        return years;
    }

    private static async Task<IReadOnlyList<int>> ScanUsageYearsAsync(
        GatewayDbContext db,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken)
    {
        var years = new HashSet<int>();
        var query = db.LogicalRequests.AsNoTracking().Select(static row => row.StartedAtUtc);
        await foreach (var startedAtUtc in query.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            var utc = DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc);
            years.Add(TimeZoneInfo.ConvertTimeFromUtc(utc, timeZone).Year);
        }

        return years.OrderDescending().ToArray();
    }

    private static async Task<bool> HasUsageInLocalYearAsync(
        GatewayDbContext db,
        int year,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken)
    {
        var localYearStartTicks = new DateTime(year, 1, 1).Ticks;
        var localYearEndTicks = year == DateTime.MaxValue.Year
            ? MaximumDateTimeTicksExclusive
            : new DateTime(year + 1, 1, 1).Ticks;

        // The interior is in this year for every valid UTC offset; only the boundary windows need conversion.
        var guaranteedStartTicks = localYearStartTicks + MaximumTimeZoneOffsetTicks;
        var guaranteedEndTicks = localYearEndTicks - MaximumTimeZoneOffsetTicks;
        if (await HasStartedAtUtcInRangeAsync(
                db, guaranteedStartTicks, guaranteedEndTicks, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        return await HasLocalYearAtBoundaryAsync(
                   db, localYearStartTicks, year, timeZone, cancellationToken).ConfigureAwait(false)
            || await HasLocalYearAtBoundaryAsync(
                   db, localYearEndTicks, year, timeZone, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasLocalYearAtBoundaryAsync(
        GatewayDbContext db,
        long localBoundaryTicks,
        int expectedYear,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken)
    {
        var fromTicks = localBoundaryTicks - MaximumTimeZoneOffsetTicks;
        var untilTicks = localBoundaryTicks + MaximumTimeZoneOffsetTicks + 1L;
        var query = StartedAtUtcRange(db, fromTicks, untilTicks).Select(static row => row.StartedAtUtc);
        await foreach (var startedAtUtc in query.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            var utc = DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc);
            if (TimeZoneInfo.ConvertTimeFromUtc(utc, timeZone).Year == expectedYear)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> HasStartedAtUtcInRangeAsync(
        GatewayDbContext db,
        long fromTicks,
        long untilTicks,
        CancellationToken cancellationToken)
        => await StartedAtUtcRange(db, fromTicks, untilTicks)
            .AnyAsync(cancellationToken)
            .ConfigureAwait(false);

    private static IQueryable<LogicalRequestRow> StartedAtUtcRange(
        GatewayDbContext db,
        long fromTicks,
        long untilTicks)
    {
        var query = db.LogicalRequests.AsNoTracking();
        if (fromTicks >= untilTicks
            || untilTicks <= DateTime.MinValue.Ticks
            || fromTicks > DateTime.MaxValue.Ticks)
        {
            return query.Where(static _ => false);
        }

        if (fromTicks > DateTime.MinValue.Ticks)
        {
            var fromUtc = new DateTime(fromTicks, DateTimeKind.Utc);
            query = query.Where(row => row.StartedAtUtc >= fromUtc);
        }

        if (untilTicks <= DateTime.MaxValue.Ticks)
        {
            var untilUtc = new DateTime(untilTicks, DateTimeKind.Utc);
            query = query.Where(row => row.StartedAtUtc < untilUtc);
        }

        return query;
    }

    /// <summary>Reads recent usage attempts once and groups performance by provider and provider model.</summary>
    public async Task<UsagePerformanceSnapshot> GetPerformanceSnapshotAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
    {
        var accumulator = new UsagePerformanceAccumulator();
        await StreamRecordsAsync(from, null, accumulator.Add, cancellationToken).ConfigureAwait(false);
        return accumulator.Build();
    }

    /// <summary>Reads the full twelve-hour sidebar window once and aggregates cost and performance.</summary>
    public async Task<SidebarCostSnapshot> GetSidebarCostSnapshotAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var until = now.ToUniversalTime();
        var from = until.AddHours(-12);
        var summaryAccumulator = new UsageSummaryAccumulator(from, strictSucceededStatus: true);
        var performanceAccumulator = new UsagePerformanceAccumulator(includeGroups: false);

        await StreamRecordsAsync(from, until, record =>
        {
            if (!SidebarCostAggregator.IsDiagnostic(record))
            {
                summaryAccumulator.Add(record);
                performanceAccumulator.Add(record);
            }
        }, cancellationToken).ConfigureAwait(false);

        return new SidebarCostSnapshot(from, until, summaryAccumulator.Build(), performanceAccumulator.BuildOverall());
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

    public Task<IReadOnlyList<UsageRecord>> GetRecentAsync(
        int maximum,
        DateTimeOffset? from,
        DateTimeOffset? until,
        CancellationToken cancellationToken = default)
    {
        ValidateMaximum(maximum);
        return ReadRecordsAsync(from, maximum, cancellationToken, until);
    }

    private static void ValidateMaximum(int maximum)
    {
        if (maximum is < 1 or > MaximumRecords)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }
    }

    private async Task StreamRecordsAsync(
        DateTimeOffset? from,
        DateTimeOffset? until,
        Action<UsageRecord> processRecord,
        CancellationToken cancellationToken)
    {
        _recordsRead?.Invoke();
        await using var db = new GatewayDbContext(_options);

        IQueryable<LogicalRequestRow> requestQuery = db.LogicalRequests.AsNoTracking();
        if (from is { } fromVal)
        {
            var utc = fromVal.UtcDateTime;
            requestQuery = requestQuery.Where(r => r.StartedAtUtc >= utc);
        }

        if (until is { } untilVal)
        {
            var utc = untilVal.UtcDateTime;
            requestQuery = requestQuery.Where(r => r.StartedAtUtc < utc);
        }

        var query = from r in requestQuery
                    from a in db.UpstreamAttempts.AsNoTracking()
                        .Where(att => att.LogicalRequestId == r.Id)
                        .DefaultIfEmpty()
                    orderby r.StartedAtUtc, r.Id, (int?)a.AttemptNumber
                    select new { Request = r, Attempt = a };

        LogicalRequestRow? currentRequest = null;
        List<UsageAttempt>? currentAttempts = null;

        await foreach (var row in query.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (currentRequest is null || currentRequest.Id != row.Request.Id)
            {
                if (currentRequest is not null)
                {
                    processRecord(new UsageRecord(
                        currentRequest.Id,
                        new DateTimeOffset(currentRequest.StartedAtUtc, TimeSpan.Zero),
                        currentRequest.PublicModelId,
                        currentRequest.IsStreaming,
                        currentRequest.FinalStatusCode,
                        currentRequest.DurationMilliseconds,
                        currentAttempts ?? (IReadOnlyList<UsageAttempt>)[],
                        ParseStatus(currentRequest.FinalStatus),
                        currentRequest.FinishedAtUtc is { } finishedAtUtc
                            ? new DateTimeOffset(finishedAtUtc, TimeSpan.Zero)
                            : null));
                }

                currentRequest = row.Request;
                currentAttempts = row.Attempt is not null ? new List<UsageAttempt>() : null;
            }

            if (row.Attempt is not null)
            {
                currentAttempts ??= new List<UsageAttempt>();
                currentAttempts.Add(ToAttempt(row.Attempt));
            }
        }

        if (currentRequest is not null)
        {
            processRecord(new UsageRecord(
                currentRequest.Id,
                new DateTimeOffset(currentRequest.StartedAtUtc, TimeSpan.Zero),
                currentRequest.PublicModelId,
                currentRequest.IsStreaming,
                currentRequest.FinalStatusCode,
                currentRequest.DurationMilliseconds,
                currentAttempts ?? (IReadOnlyList<UsageAttempt>)[],
                ParseStatus(currentRequest.FinalStatus),
                currentRequest.FinishedAtUtc is { } finishedAtUtc
                    ? new DateTimeOffset(finishedAtUtc, TimeSpan.Zero)
                    : null));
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
                ParseStatus(row.FinalStatus),
                row.FinishedAtUtc is { } finishedAtUtc
                    ? new DateTimeOffset(finishedAtUtc, TimeSpan.Zero)
                    : null))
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
            SafeLogFields.ErrorCode(row.FailureReason),
            row.OAuthAccountScopeKey,
            row.ProviderCredentialId,
            UsageServiceTier.Normalize(row.RequestedServiceTier),
            UsageServiceTier.Normalize(row.ReportedServiceTier));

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
            FailureReason = SafeLogFields.ErrorCode(attempt.FailureReason),
            OAuthAccountScopeKey = attempt.OAuthAccountScopeKey,
            ProviderCredentialId = attempt.ProviderCredentialId,
            RequestedServiceTier = UsageServiceTier.Normalize(attempt.RequestedServiceTier),
            ReportedServiceTier = UsageServiceTier.Normalize(attempt.ReportedServiceTier)
        };

    private static LogicalRequestStatus ParseStatus(string value)
        => Enum.TryParse<LogicalRequestStatus>(value, ignoreCase: true, out var status) ? status : LogicalRequestStatus.Failed;
}
