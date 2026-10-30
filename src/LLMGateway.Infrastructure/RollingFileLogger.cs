using System.Collections.Concurrent;
using System.Text;

namespace LLMGateway.Infrastructure;

/// <summary>Writes bounded text logs below the application's owned data directory.</summary>
public static class RollingFileLogger
{
    private const int MaximumEntryBytes = 16 * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static void AppendLine(
        IDataDirectoryProvider directories,
        string relativePath,
        string line,
        long maxFileBytes,
        bool flushToDisk = false)
        => AppendLineAsync(directories, relativePath, line, maxFileBytes, flushToDisk: flushToDisk).GetAwaiter().GetResult();

    public static async Task AppendLineAsync(
        IDataDirectoryProvider directories,
        string relativePath,
        string line,
        long maxFileBytes,
        CancellationToken cancellationToken = default,
        bool flushToDisk = false)
    {
        ArgumentNullException.ThrowIfNull(directories);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(line);
        if (maxFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), "The log file limit must be positive.");
        }

        var path = directories.GetFilePath(relativePath);
        await AppendLineToPathAsync(path, line, maxFileBytes, cancellationToken, flushToDisk).ConfigureAwait(false);
    }

    internal static void AppendLineToPath(
        string path,
        string line,
        long maxFileBytes,
        bool flushToDisk = false)
        => AppendLineToPathAsync(path, line, maxFileBytes, CancellationToken.None, flushToDisk).GetAwaiter().GetResult();

    private static async Task AppendLineToPathAsync(
        string path,
        string line,
        long maxFileBytes,
        CancellationToken cancellationToken,
        bool flushToDisk)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(line);
        if (maxFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), "The log file limit must be positive.");
        }

        var maximumEntryBytes = (int)Math.Min(maxFileBytes, MaximumEntryBytes);
        var content = LimitUtf8(line + Environment.NewLine, maximumEntryBytes);
        var bytes = Utf8.GetBytes(content);
        var processLock = ProcessLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        using var lockTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lockTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        var processLockAcquired = false;
        try
        {
            try
            {
                await processLock.WaitAsync(lockTimeout.Token).ConfigureAwait(false);
                processLockAcquired = true;
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("Timed out waiting for the log file lock.", exception);
            }

            FileStream fileLock;
            try
            {
                fileLock = await AcquireFileLockAsync(path + ".lock", lockTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException("Timed out waiting for the log file lock.", exception);
            }

            using (fileLock)
            {
            RotateIfNeeded(path, bytes.LongLength, maxFileBytes);

            using var stream = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            stream.Seek(0, SeekOrigin.End);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (flushToDisk)
            {
                stream.Flush(flushToDisk: true);
            }
            }
        }
        finally
        {
            if (processLockAcquired)
            {
                processLock.Release();
            }
        }
    }

    private static async Task<FileStream> AcquireFileLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        const int maximumAttempts = 80;
        for (var attempt = 0; attempt < maximumAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException("Timed out waiting for the log file lock.");
    }

    private static void RotateIfNeeded(string path, long appendedBytes, long maxFileBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (info.Length <= maxFileBytes && info.Length + appendedBytes <= maxFileBytes))
        {
            return;
        }

        var oldPath = path + ".old";
        if (File.Exists(oldPath))
        {
            File.Delete(oldPath);
        }

        File.Move(path, oldPath);
    }

    private static string LimitUtf8(string value, int maximumBytes)
    {
        if (Utf8.GetByteCount(value) <= maximumBytes)
        {
            return value;
        }

        const string fullSuffix = " [truncated]";
        var suffix = LimitSuffix(fullSuffix, maximumBytes);
        var contentBudget = maximumBytes - Utf8.GetByteCount(suffix);
        var builder = new StringBuilder(Math.Min(value.Length, contentBudget));
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > contentBudget)
            {
                break;
            }

            builder.Append(rune.ToString());
            bytes += runeBytes;
        }

        builder.Append(suffix);
        return builder.ToString();
    }

    private static string LimitSuffix(string suffix, int maximumBytes)
    {
        var builder = new StringBuilder();
        var bytes = 0;
        foreach (var rune in suffix.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maximumBytes)
            {
                break;
            }

            builder.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }

        return builder.ToString();
    }
}
