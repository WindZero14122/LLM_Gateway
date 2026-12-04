using System.Threading.Channels;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Server;

/// <summary>
/// Serializes usage writes through a bounded queue and resolves each write only
/// after its batch commits or a durable failure warning has been emitted.
/// </summary>
public sealed class QueuedUsageLedger : IUsageLedger, IHostedService
{
    private const int QueueCapacity = 128;
    private const int DefaultMaximumBatchSize = 64;
    private const int MaximumWriteAttempts = 3;
    private static readonly TimeSpan DefaultBatchWindow = TimeSpan.Zero;

    private readonly SqliteUsageLedger _inner;
    private readonly IAuditSink _auditSink;
    private readonly ILogger<QueuedUsageLedger> _logger;
    private readonly Func<IReadOnlyList<UsageRecord>, CancellationToken, Task> _persistBatch;
    private readonly Channel<PendingRecord> _queue;
    private readonly object _lifecycleSync = new();
    private Task? _worker;
    private long _pendingRecords;

    public QueuedUsageLedger(
        SqliteUsageLedger inner,
        IAuditSink auditSink,
        ILogger<QueuedUsageLedger> logger)
        : this(inner, auditSink, logger, inner.RecordBatchAsync, QueueCapacity, DefaultMaximumBatchSize, DefaultBatchWindow)
    {
    }

    internal QueuedUsageLedger(
        SqliteUsageLedger inner,
        IAuditSink auditSink,
        ILogger<QueuedUsageLedger> logger,
        Func<IReadOnlyList<UsageRecord>, CancellationToken, Task> persistBatch,
        int queueCapacity,
        int maximumBatchSize,
        TimeSpan batchWindow)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _auditSink = auditSink ?? throw new ArgumentNullException(nameof(auditSink));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _persistBatch = persistBatch ?? throw new ArgumentNullException(nameof(persistBatch));
        if (queueCapacity < maximumBatchSize || maximumBatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        if (batchWindow < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(batchWindow));

        _queue = Channel.CreateBounded<PendingRecord>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        MaximumBatchSize = maximumBatchSize;
        BatchWindow = batchWindow;
    }

    private int MaximumBatchSize { get; }
    private TimeSpan BatchWindow { get; }
    internal int BufferedRecordCount => _queue.Reader.CanCount ? _queue.Reader.Count : -1;
    internal long PendingRecordCount => Interlocked.Read(ref _pendingRecords);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycleSync)
            _worker ??= Task.Run(ProcessQueueAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        var worker = _worker;
        if (worker is null)
            return;

        try
        {
            await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var pending = Interlocked.Read(ref _pendingRecords);
            TryLogCritical(
                null,
                "The usage ledger did not drain before host shutdown; {PendingRecordCount} records remain unconfirmed.",
                pending);
            TryWriteShutdownWarning(pending);
        }
    }

    public async Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_lifecycleSync)
            _worker ??= Task.Run(ProcessQueueAsync, CancellationToken.None);

        var pending = new PendingRecord(record with { Attempts = record.Attempts.ToArray() });
        Interlocked.Increment(ref _pendingRecords);

        try
        {
            // Once a completed inference is handed to the ledger, request
            // cancellation must not discard it while it waits for queue space.
            await _queue.Writer.WriteAsync(pending, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Interlocked.Decrement(ref _pendingRecords);
            ReportUnpersisted([pending], exception);
            return;
        }

        await pending.Completion.Task.ConfigureAwait(false);
    }

    public Task<UsageHomeSnapshot> GetHomeSnapshotAsync(
        DateTimeOffset? from = null,
        CancellationToken cancellationToken = default)
        => _inner.GetHomeSnapshotAsync(from, cancellationToken);

    public Task<UsageSummary> GetSummaryAsync(
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
        => _inner.GetSummaryAsync(from, providerId, providerModelId, cancellationToken);

    public Task<IReadOnlyList<UsageGroup>> GetGroupsAsync(
        UsageGroupBy groupBy,
        DateTimeOffset? from = null,
        string? providerId = null,
        string? providerModelId = null,
        CancellationToken cancellationToken = default)
        => _inner.GetGroupsAsync(groupBy, from, providerId, providerModelId, cancellationToken);

    public Task<IReadOnlyList<UsageRecord>> GetRecentAsync(
        int maximum = 100,
        CancellationToken cancellationToken = default)
        => _inner.GetRecentAsync(maximum, cancellationToken);

    private async Task ProcessQueueAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var batch = new List<PendingRecord>(MaximumBatchSize);
                DrainAvailable(batch);
                if (batch.Count < MaximumBatchSize && BatchWindow > TimeSpan.Zero && !_queue.Reader.Completion.IsCompleted)
                {
                    await Task.Delay(BatchWindow).ConfigureAwait(false);
                    DrainAvailable(batch);
                }

                await PersistBatchAsync(batch).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _queue.Writer.TryComplete(exception);
            var stranded = new List<PendingRecord>();
            while (_queue.Reader.TryRead(out var pending))
                stranded.Add(pending);

            if (stranded.Count > 0)
            {
                try
                {
                    ReportUnpersisted(stranded, exception);
                }
                finally
                {
                    CompleteBatch(stranded);
                }
            }
            TryLogCritical(exception.GetType().Name, "The usage ledger writer stopped unexpectedly.");
        }
    }

    private void DrainAvailable(List<PendingRecord> batch)
    {
        while (batch.Count < MaximumBatchSize && _queue.Reader.TryRead(out var pending))
            batch.Add(pending);
    }

    private async Task PersistBatchAsync(IReadOnlyList<PendingRecord> batch)
    {
        if (batch.Count == 0)
            return;

        var records = batch.Select(static pending => pending.Record).ToArray();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _persistBatch(records, CancellationToken.None).ConfigureAwait(false);
                CompleteBatch(batch);
                return;
            }
            catch (Exception exception) when (attempt < MaximumWriteAttempts && IsTransientPersistenceFailure(exception))
            {
                TryLogWarning(
                    exception.GetType().Name,
                    "Retrying usage batch persistence after transient SQLite failure; attempt {Attempt} of {MaximumAttempts}.",
                    attempt,
                    MaximumWriteAttempts);
                await Task.Delay(TimeSpan.FromMilliseconds(40 * attempt)).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                try
                {
                    ReportUnpersisted(batch, exception);
                }
                finally
                {
                    CompleteBatch(batch);
                }
                return;
            }
        }
    }

    private void CompleteBatch(IReadOnlyList<PendingRecord> batch)
    {
        foreach (var pending in batch)
        {
            Interlocked.Decrement(ref _pendingRecords);
            pending.Completion.TrySetResult();
        }
    }

    private static bool IsTransientPersistenceFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException)
                return true;
            if (current is SqliteException sqliteException && sqliteException.SqliteErrorCode is 5 or 6)
                return true;
        }

        return false;
    }

    private void ReportUnpersisted(IReadOnlyList<PendingRecord> batch, Exception exception)
    {
        TryLogError(
            exception.GetType().Name,
            "Failed to persist a usage batch after retries; {RecordCount} logical requests were not saved.",
            batch.Count);

        foreach (var pending in batch)
        {
            try
            {
                _auditSink.Record(new AuditEvent(
                    DateTimeOffset.UtcNow,
                    "usage.record.failed",
                    RequestId: pending.Record.RequestId,
                    ErrorCode: "usage_record_failed"));
            }
            catch (Exception auditException)
            {
                TryLogCritical(
                    auditException.GetType().Name,
                    "Failed to write the usage persistence warning for request {RequestId}.",
                    pending.Record.RequestId);
            }
        }
    }

    private void TryWriteShutdownWarning(long pending)
    {
        if (pending <= 0)
            return;

        try
        {
            _auditSink.Record(new AuditEvent(
                DateTimeOffset.UtcNow,
                "usage.drain.incomplete",
                ErrorCode: "usage_records_unconfirmed"));
        }
        catch (Exception exception)
        {
            TryLogCritical(exception.GetType().Name, "Failed to write the usage drain shutdown warning.");
        }
    }

    private void TryLogWarning(string errorType, string message, params object?[] arguments)
    {
        try { _logger.LogWarning("{ErrorType}: " + message, [errorType, .. arguments]); }
        catch { }
    }

    private void TryLogError(string errorType, string message, params object?[] arguments)
    {
        try { _logger.LogError("{ErrorType}: " + message, [errorType, .. arguments]); }
        catch { }
    }

    private void TryLogCritical(string? errorType, string message, params object?[] arguments)
    {
        try { _logger.LogCritical(errorType is null ? message : "{ErrorType}: " + message, errorType is null ? arguments : [errorType, .. arguments]); }
        catch { }
    }

    private sealed class PendingRecord(UsageRecord record)
    {
        public UsageRecord Record { get; } = record;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
