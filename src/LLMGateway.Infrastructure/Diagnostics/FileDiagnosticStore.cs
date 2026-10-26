using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using LLMGateway.Core.Diagnostics;

namespace LLMGateway.Infrastructure.Diagnostics;

/// <summary>A bounded, independent store. All instances and processes coordinate before changing its files.</summary>
public sealed partial class FileDiagnosticStore : IDiagnosticStore
{
    public const long MaximumBytes = 1_000_000_000;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> Errors = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _directory;
    private readonly SemaphoreSlim _gate;
    private readonly TimeProvider _clock;
    private readonly long _maxBytes;
    private readonly int _maxRecordBytes;
    // Budget allocation units, directory entries and an interprocess lock as well as logical file bytes.
    private const int AllocationUnit = 65536;

    public FileDiagnosticStore(IDataDirectoryProvider dataDirectories, TimeProvider? timeProvider = null,
        long maxBytes = MaximumBytes, int maxRecordBytes = 262144)
    {
        _directory = Path.Combine(dataDirectories.DirectoryPath, "diagnostics");
        _gate = Gates.GetOrAdd(_directory, _ => new SemaphoreSlim(1, 1));
        _clock = timeProvider ?? TimeProvider.System;
        _maxBytes = Math.Clamp(maxBytes, 1, MaximumBytes);
        _maxRecordBytes = Math.Clamp(maxRecordBytes, 1024, 262144);
    }

    [GeneratedRegex("\\AGW-[0-9a-f]{32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TracePattern();
    public static bool IsValidTraceId(string? traceId) => traceId is not null && TracePattern().IsMatch(traceId);

    public Task<DiagnosticWriteResult> SaveAsync(DiagnosticRecord record, CancellationToken cancellationToken = default)
        => RunAsync(() =>
        {
            if (!IsValidTraceId(record.TraceId)) return FailedWrite("invalid_trace_id");
            if (record.RecordedAtUtc <= _clock.GetUtcNow() - Retention || record.RecordedAtUtc > _clock.GetUtcNow()) return FailedWrite("invalid_record_time");
            var bytes = SerializeBounded(record);
            if (bytes.Length > _maxRecordBytes) return FailedWrite("record_too_large");
            CleanupCore();
            // The temporary and replaced file can coexist until the atomic rename.
            var needed = Allocated(bytes.Length);
            foreach (var item in Records().Where(f => f.Name != record.TraceId + ".json").OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal))
            {
                if (Usage() + needed <= _maxBytes) break;
                File.Delete(item.FullName);
            }
            if (Usage() + needed > _maxBytes) return FailedWrite("capacity_unavailable");
            var destination = Path.Combine(_directory, record.TraceId + ".json");
            var temporary = Path.Combine(_directory, record.TraceId + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                           4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                File.SetLastWriteTimeUtc(temporary, record.RecordedAtUtc.UtcDateTime);
                File.Move(temporary, destination, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            Errors.TryRemove(_directory, out _);
            return new(true);
        }, new DiagnosticWriteResult(false, "storage_unavailable"), cancellationToken);

    public Task<DiagnosticRecord?> FindAsync(string traceId, CancellationToken cancellationToken = default)
        => RunAsync<DiagnosticRecord?>(() =>
        {
            CleanupCore();
            if (!IsValidTraceId(traceId)) return null;
            var file = new FileInfo(Path.Combine(_directory, traceId + ".json"));
            if (!file.Exists || file.Length > _maxRecordBytes || IsLink(file)) return null;
            var record = JsonSerializer.Deserialize<DiagnosticRecord>(File.ReadAllBytes(file.FullName), Json);
            return record?.TraceId == traceId && record.RecordedAtUtc > _clock.GetUtcNow() - Retention
                && record.RecordedAtUtc <= _clock.GetUtcNow() ? record : null;
        }, null, cancellationToken);

    public Task<DiagnosticStoreStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => RunAsync(() =>
        {
            CleanupCore();
            var records = Records().ToArray();
            var nextExpiry = records.Length == 0 ? (DateTimeOffset?)null : new DateTimeOffset(records.Min(f => f.LastWriteTimeUtc), TimeSpan.Zero) + Retention;
            return new DiagnosticStoreStatus(Usage(), records.Length, Errors.GetValueOrDefault(_directory), nextExpiry);
        }, new DiagnosticStoreStatus(0, 0, "storage_unavailable"), cancellationToken);

    public async Task CleanupAsync(CancellationToken cancellationToken = default)
        => _ = await RunAsync(() => { CleanupCore(); return true; }, false, cancellationToken).ConfigureAwait(false);

    public async Task ClearAsync(CancellationToken cancellationToken = default)
        => _ = await RunAsync(() =>
        {
            foreach (var file in OwnedFiles()) File.Delete(file.FullName);
            Errors.TryRemove(_directory, out _);
            return true;
        }, false, cancellationToken).ConfigureAwait(false);

    private DiagnosticWriteResult FailedWrite(string code)
    {
        Errors[_directory] = code;
        return new(false, code);
    }

    private async Task<T> RunAsync<T>(Func<T> operation, T fallback, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                try
                {
                    var root = new DirectoryInfo(_directory);
                    if (root.Exists && IsLink(root)) throw new IOException("diagnostic_directory_is_link");
                    // Do not traverse an injected/replaced data root either.
                    for (var parent = root.Parent; parent is not null; parent = parent.Parent)
                        if (parent.Exists && IsLink(parent)) throw new IOException("diagnostic_parent_is_link");
                    Directory.CreateDirectory(_directory);
                    FileStream? lease = null;
                    for (var attempt = 0; lease is null; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            var lockPath = Path.Combine(_directory, ".store.lock");
                            if (File.Exists(lockPath) && IsLink(new FileInfo(lockPath))) throw new UnauthorizedAccessException();
                            lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        }
                        catch (IOException) when (attempt < 40) { await Task.Delay(25, cancellationToken).ConfigureAwait(false); }
                    }
                    using (lease) return operation();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
                {
                    Errors[_directory] = "diagnostic_" + ex.GetType().Name;
                    return fallback;
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static bool IsLink(FileSystemInfo file) => (file.Attributes & FileAttributes.ReparsePoint) != 0;
    private FileInfo[] AllFiles()
    {
        var entries = new DirectoryInfo(_directory).GetFileSystemInfos();
        if (entries.Any(IsLink) || entries.Any(e => e is DirectoryInfo)) throw new IOException("unexpected_diagnostic_entry");
        return entries.Cast<FileInfo>().ToArray();
    }
    private IEnumerable<FileInfo> OwnedFiles() => AllFiles().Where(f =>
        f.Extension is ".json" or ".tmp" && IsValidTraceId(Path.GetFileNameWithoutExtension(f.Name)));
    private IEnumerable<FileInfo> Records() => OwnedFiles().Where(f => f.Extension == ".json");
    private static long Allocated(long bytes) => ((bytes + AllocationUnit - 1) / AllocationUnit + 1) * AllocationUnit;
    private long Usage() => AllFiles().Sum(f => Allocated(f.Length)) + AllocationUnit;

    private void CleanupCore()
    {
        var cutoff = _clock.GetUtcNow() - Retention;
        foreach (var file in OwnedFiles())
        {
            // Files' timestamps are set to the immutable record creation time, never lookup time.
            if (file.Extension == ".tmp" || file.LastWriteTimeUtc <= cutoff.UtcDateTime) File.Delete(file.FullName);
        }
        foreach (var file in Records().OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal))
        {
            if (Usage() <= _maxBytes) break;
            File.Delete(file.FullName);
        }
        if (Usage() > _maxBytes) Errors[_directory] = "capacity_blocked_by_unowned_files";
    }

    private byte[] SerializeBounded(DiagnosticRecord record)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        if (bytes.Length <= _maxRecordBytes) return bytes;
        record = record with
        {
            Truncated = true,
            ErrorSummary = "Diagnostic details exceeded the record limit.",
            Configuration = record.Configuration.Take(48).ToDictionary(k => k.Key, v => v.Value.Length > 256 ? v.Value[..256] : v.Value),
            Attempts = record.Attempts.TakeLast(32).Select(a => a with
            { Configuration = new Dictionary<string, string> { ["details"] = "truncated" } }).ToArray()
        };
        bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        if (bytes.Length <= _maxRecordBytes) return bytes;
        return JsonSerializer.SerializeToUtf8Bytes(record with { Attempts = [], Configuration = new Dictionary<string, string>() }, Json);
    }
}
