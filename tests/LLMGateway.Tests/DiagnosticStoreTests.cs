using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Diagnostics;

namespace LLMGateway.Tests;

public sealed class DiagnosticStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgw-diagnostic-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new();
    private LocalAppDataDirectoryProvider Directories => new("LLMGateway", _root);
    private FileDiagnosticStore Store(long max = FileDiagnosticStore.MaximumBytes, int recordLimit = 262144)
        => new(Directories, _clock, max, recordLimit);
    private DiagnosticRecord Record(string? id = null) => new(id ?? "GW-" + Guid.NewGuid().ToString("N"), "request", _clock.GetUtcNow(), _clock.GetUtcNow(),
        "test", "POST", "/v1/responses", 502, "upstream", "upstream_failed", "No body retained", new Dictionary<string, string> { ["model"] = "test" }, []);

    [Fact]
    public async Task Records_are_queryable_across_instances_and_do_not_extend_retention()
    {
        var record = Record();
        Assert.True((await Store().SaveAsync(record)).Saved);
        _clock.Advance(TimeSpan.FromDays(6));
        Assert.Equal(record.TraceId, (await Store().FindAsync(record.TraceId))?.TraceId);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Null(await Store().FindAsync(record.TraceId));
        Assert.Equal(0, (await Store().GetStatusAsync()).Count);
        Assert.False(File.Exists(Path.Combine(Directories.DirectoryPath, "diagnostics", record.TraceId + ".json")));
    }

    [Fact]
    public async Task Capacity_evicts_oldest_before_reserving_space_for_new_record()
    {
        var first = Record();
        Assert.True((await Store(650000).SaveAsync(first)).Saved);
        for (var i = 0; i < 4; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await Store(650000).SaveAsync(Record())).Saved);
        }
        Assert.Null(await Store(650000).FindAsync(first.TraceId));
        Assert.InRange((await Store(650000).GetStatusAsync()).Bytes, 1, 650000);
    }

    [Fact]
    public async Task Concurrent_instances_respect_the_same_capacity_budget()
    {
        var tasks = Enumerable.Range(0, 40).Select(_ => Store(650000).SaveAsync(Record()));
        Assert.All(await Task.WhenAll(tasks), result => Assert.True(result.Saved));
        var status = await Store(650000).GetStatusAsync();
        Assert.InRange(status.Bytes, 1, 650000);
        Assert.InRange(status.Count, 1, 3);
    }

    [Theory]
    [InlineData("../../auth.json")]
    [InlineData("GW-../../auth.json")]
    [InlineData("GW-ABCDEF01234567890123456789012345")]
    [InlineData("GW-01234567890123456789012345678901\n")]
    public async Task Invalid_codes_cannot_be_used_as_file_paths(string trace)
    {
        Assert.False(FileDiagnosticStore.IsValidTraceId(trace));
        Assert.False((await Store().SaveAsync(Record(trace))).Saved);
        Assert.Null(await Store().FindAsync(trace));
    }

    [Fact]
    public async Task Oversized_records_are_truncated_but_keep_identity_and_error()
    {
        var record = Record() with { Configuration = Enumerable.Range(0, 200).ToDictionary(i => "field" + i, _ => new string('x', 10000)) };
        Assert.True((await Store(recordLimit: 8192).SaveAsync(record)).Saved);
        var saved = await Store().FindAsync(record.TraceId);
        Assert.NotNull(saved);
        Assert.True(saved.Truncated);
        Assert.Equal(record.ErrorCode, saved.ErrorCode);
        Assert.True(new FileInfo(Path.Combine(Directories.DirectoryPath, "diagnostics", record.TraceId + ".json")).Length <= 8192);
    }

    [Fact]
    public async Task Cleanup_removes_owned_orphan_temporary_files_but_preserves_unrelated_files()
    {
        var store = Store();
        await store.CleanupAsync();
        var directory = Path.Combine(Directories.DirectoryPath, "diagnostics");
        var orphan = Path.Combine(directory, Record().TraceId + ".tmp");
        await File.WriteAllTextAsync(orphan, "partial");
        await File.WriteAllTextAsync(Path.Combine(directory, "keep.txt"), "unrelated");
        await store.CleanupAsync();
        Assert.False(File.Exists(orphan));
        await store.ClearAsync();
        Assert.True(File.Exists(Path.Combine(directory, "keep.txt")));
    }

    [Fact]
    public async Task Corruption_and_unwritable_location_are_reported_without_throwing()
    {
        var store = Store();
        var record = Record();
        await store.SaveAsync(record);
        await File.WriteAllTextAsync(Path.Combine(Directories.DirectoryPath, "diagnostics", record.TraceId + ".json"), "{broken");
        Assert.Null(await store.FindAsync(record.TraceId));
        Assert.NotNull((await store.GetStatusAsync()).LastError);
        // A directory where a file belongs is a deterministic IO failure, including under administrator accounts.
        Directory.CreateDirectory(Path.Combine(Directories.DirectoryPath, "diagnostics", "unexpected"));
        Assert.False((await store.SaveAsync(Record())).Saved);
        Assert.NotNull((await store.GetStatusAsync()).LastError);
    }

    [Fact]
    public async Task Replacing_a_record_is_atomic_and_does_not_create_unbounded_backups()
    {
        var store = Store();
        var record = Record();
        await store.SaveAsync(record);
        await store.SaveAsync(record with { StatusCode = 504 });
        Assert.Equal(504, (await store.FindAsync(record.TraceId))!.StatusCode);
        Assert.Equal(1, (await store.GetStatusAsync()).Count);
        Assert.Empty(Directory.GetFiles(Path.Combine(Directories.DirectoryPath, "diagnostics"), "*.tmp"));
    }

    [Fact]
    public async Task A_second_process_lock_prevents_uncoordinated_writes()
    {
        var store = Store();
        await store.CleanupAsync();
        var path = Path.Combine(Directories.DirectoryPath, "diagnostics", ".store.lock");
        using (var lease = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(Record(), cancellation.Token));
        }
        Assert.True((await store.SaveAsync(Record())).Saved);
    }

    [Fact]
    public async Task Hosted_cleanup_expires_records_without_an_enabled_mode_or_a_query()
    {
        var store = new FileDiagnosticStore(Directories);
        var record = Record() with { RecordedAtUtc = DateTimeOffset.UtcNow - FileDiagnosticStore.Retention + TimeSpan.FromSeconds(1) };
        Assert.True((await store.SaveAsync(record)).Saved);
        var path = Path.Combine(Directories.DirectoryPath, "diagnostics", record.TraceId + ".json");
        using var service = new LLMGateway.Server.Diagnostics.DiagnosticCleanupService(store);
        await service.StartAsync(CancellationToken.None);
        try
        {
            for (var attempt = 0; attempt < 40 && File.Exists(path); attempt++) await Task.Delay(100);
            Assert.False(File.Exists(path));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 26, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan span) => _now += span;
    }
}
