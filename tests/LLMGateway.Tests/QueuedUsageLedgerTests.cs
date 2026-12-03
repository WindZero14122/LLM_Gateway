using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class QueuedUsageLedgerTests : IDisposable
{
    private readonly List<string> _temporaryRoots = [];

    [Fact]
    public async Task Concurrent_records_share_a_batch_and_complete_after_commit()
    {
        var batchWritten = new TaskCompletionSource<IReadOnlyList<UsageRecord>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = CreateLedger(
            (records, _) =>
            {
                batchWritten.TrySetResult(records);
                return Task.CompletedTask;
            },
            queueCapacity: 8,
            maximumBatchSize: 8,
            batchWindow: TimeSpan.FromMilliseconds(80));
        await ledger.StartAsync(CancellationToken.None);

        var first = ledger.RecordAsync(CreateRecord("first"));
        var second = ledger.RecordAsync(CreateRecord("second"));
        var batch = await batchWritten.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.WhenAll(first, second);

        Assert.Equal(2, batch.Count);
        Assert.Contains(batch, record => record.RequestId == "first");
        Assert.Contains(batch, record => record.RequestId == "second");
        await ledger.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Queue_backpressure_blocks_producers_and_shutdown_drains_accepted_records()
    {
        var firstWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new List<string>();
        var ledger = CreateLedger(
            async (records, _) =>
            {
                if (records[0].RequestId == "first")
                {
                    firstWriteStarted.TrySetResult();
                    await releaseFirstWrite.Task.ConfigureAwait(false);
                }
                else if (records[0].RequestId == "second")
                {
                    secondWriteStarted.TrySetResult();
                    await releaseSecondWrite.Task.ConfigureAwait(false);
                }

                lock (persisted)
                    persisted.AddRange(records.Select(static record => record.RequestId));
            },
            queueCapacity: 1,
            maximumBatchSize: 1,
            batchWindow: TimeSpan.Zero);
        await ledger.StartAsync(CancellationToken.None);

        var first = ledger.RecordAsync(CreateRecord("first"));
        await firstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = ledger.RecordAsync(CreateRecord("second"));
        var third = ledger.RecordAsync(CreateRecord("third"));
        await Task.Delay(30);

        Assert.False(third.IsCompleted);
        Assert.Equal(1, ledger.BufferedRecordCount);
        releaseFirstWrite.TrySetResult();
        await secondWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(30);
        Assert.False(third.IsCompleted);
        Assert.Equal(1, ledger.BufferedRecordCount);
        var stop = ledger.StopAsync(CancellationToken.None);
        Assert.False(stop.IsCompleted);

        releaseSecondWrite.TrySetResult();
        await Task.WhenAll(first, second, third, stop);

        Assert.Equal(3, persisted.Count);
        Assert.Contains("first", persisted);
        Assert.Contains("second", persisted);
        Assert.Contains("third", persisted);
        Assert.Equal(0, ledger.PendingRecordCount);
    }

    [Fact]
    public async Task Retries_transient_sqlite_lock_failures_before_reporting_success()
    {
        var writes = 0;
        var audit = new TestAuditSink();
        var ledger = CreateLedger(
            (_, _) =>
            {
                if (Interlocked.Increment(ref writes) < 3)
                    throw new SqliteException("database is locked", 5);
                return Task.CompletedTask;
            },
            audit,
            queueCapacity: 4,
            maximumBatchSize: 4,
            batchWindow: TimeSpan.Zero);
        await ledger.StartAsync(CancellationToken.None);

        await ledger.RecordAsync(CreateRecord("retry-request"));

        Assert.Equal(3, writes);
        Assert.Empty(audit.Events);
        await ledger.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Request_cancellation_does_not_drop_an_enqueued_record()
    {
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = CreateLedger(
            (_, _) =>
            {
                persisted.TrySetResult();
                return Task.CompletedTask;
            },
            queueCapacity: 4,
            maximumBatchSize: 4,
            batchWindow: TimeSpan.Zero);
        await ledger.StartAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        var write = ledger.RecordAsync(CreateRecord("cancelled-request"), cancellation.Token);
        cancellation.Cancel();
        await write.WaitAsync(TimeSpan.FromSeconds(3));

        await persisted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, ledger.PendingRecordCount);
        await ledger.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Shutdown_timeout_emits_a_warning_and_worker_can_finish_the_drain()
    {
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audit = new TestAuditSink();
        var ledger = CreateLedger(
            async (_, _) =>
            {
                writeStarted.TrySetResult();
                await releaseWrite.Task.ConfigureAwait(false);
            },
            audit,
            queueCapacity: 4,
            maximumBatchSize: 4,
            batchWindow: TimeSpan.Zero);
        await ledger.StartAsync(CancellationToken.None);

        var write = ledger.RecordAsync(CreateRecord("shutdown-drain-request"));
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await ledger.StopAsync(shutdownTimeout.Token);

        var warning = Assert.Single(audit.Events);
        Assert.Equal("usage.drain.incomplete", warning.Operation);
        Assert.Equal("usage_records_unconfirmed", warning.ErrorCode);
        Assert.False(write.IsCompleted);

        releaseWrite.TrySetResult();
        await write.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, ledger.PendingRecordCount);
    }

    [Fact]
    public async Task Gateway_host_registers_and_drains_the_same_usage_ledger_instance()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
        try
        {
            await using (var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories))
            {
                var ledger = app.Services.GetRequiredService<IUsageLedger>();
                Assert.Same(ledger, app.Services.GetRequiredService<QueuedUsageLedger>());
                await app.StartAsync();

                var write = ledger.RecordAsync(CreateRecord("host-drain-request"));
                await app.StopAsync();
                await write.WaitAsync(TimeSpan.FromSeconds(5));
            }

            var stored = await new SqliteUsageLedger(directories).GetRecentAsync();
            Assert.Equal("host-drain-request", Assert.Single(stored).RequestId);
        }
        finally
        {
            ClearDatabasePools(root);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Final_write_failure_is_warned_and_does_not_escape_to_the_request()
    {
        var audit = new TestAuditSink();
        var ledger = CreateLedger(
            (_, _) => throw new InvalidOperationException("private response body"),
            audit,
            queueCapacity: 4,
            maximumBatchSize: 4,
            batchWindow: TimeSpan.Zero);
        await ledger.StartAsync(CancellationToken.None);

        var record = CreateRecord("failed-request");
        var error = await Record.ExceptionAsync(() => ledger.RecordAsync(record));

        Assert.Null(error);
        var warning = Assert.Single(audit.Events);
        Assert.Equal("usage.record.failed", warning.Operation);
        Assert.Equal("failed-request", warning.RequestId);
        Assert.Equal("usage_record_failed", warning.ErrorCode);
        Assert.DoesNotContain("private response body", System.Text.Json.JsonSerializer.Serialize(warning), StringComparison.Ordinal);
        await ledger.StopAsync(CancellationToken.None);
    }

    private QueuedUsageLedger CreateLedger(
        Func<IReadOnlyList<UsageRecord>, CancellationToken, Task> persistBatch,
        int queueCapacity,
        int maximumBatchSize,
        TimeSpan batchWindow)
        => CreateLedger(persistBatch, new TestAuditSink(), queueCapacity, maximumBatchSize, batchWindow);

    private QueuedUsageLedger CreateLedger(
        Func<IReadOnlyList<UsageRecord>, CancellationToken, Task> persistBatch,
        TestAuditSink audit,
        int queueCapacity,
        int maximumBatchSize,
        TimeSpan batchWindow)
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        _temporaryRoots.Add(root);
        var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
        var inner = new SqliteUsageLedger(directories);
        return new QueuedUsageLedger(
            inner,
            audit,
            NullLogger<QueuedUsageLedger>.Instance,
            persistBatch,
            queueCapacity,
            maximumBatchSize,
            batchWindow);
    }

    private static UsageRecord CreateRecord(string requestId)
        => new(
            requestId,
            DateTimeOffset.UtcNow,
            "test-model",
            IsStreaming: false,
            FinalStatusCode: 200,
            DurationMilliseconds: 10,
            Attempts: [new UsageAttempt(
                "provider",
                "provider-model",
                "upstream-model",
                200,
                IsWinner: true,
                WasCancelled: false,
                UsageTokens.Unknown,
                TimeToFirstMeaningfulOutputMilliseconds: null,
                DurationMilliseconds: 10)]);

    private sealed class TestAuditSink : IAuditSink
    {
        private readonly object _sync = new();
        private readonly List<AuditEvent> _events = [];

        public IReadOnlyList<AuditEvent> Events
        {
            get
            {
                lock (_sync)
                    return _events.ToArray();
            }
        }

        public void Record(AuditEvent auditEvent)
        {
            lock (_sync)
                _events.Add(auditEvent);
        }
    }

    public void Dispose()
    {
        foreach (var root in _temporaryRoots)
        {
            ClearDatabasePools(root);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void ClearDatabasePools(string root)
    {
        var databasePath = Path.Combine(root, "GatewayData", "gateway.db");
        using var readConnection = new SqliteConnection($"Data Source={databasePath}");
        using var writeConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            DefaultTimeout = 2
        }.ToString());
        SqliteConnection.ClearPool(readConnection);
        SqliteConnection.ClearPool(writeConnection);
    }
}
