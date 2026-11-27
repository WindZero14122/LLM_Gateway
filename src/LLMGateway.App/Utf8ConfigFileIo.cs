using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.App;

internal sealed record Utf8ConfigFileSnapshot(string Path, string? Text, string Hash, Encoding Encoding);

internal static class Utf8ConfigFileIo
{
    public const int MaximumConfigBytes = 4 * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static SemaphoreSlim GetLock(string fullPath) =>
        PathLocks.GetOrAdd(fullPath, static _ => new SemaphoreSlim(1, 1));

    public static Utf8ConfigFileSnapshot Read(string path, string displayName)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            return new(fullPath, null, "missing", new UTF8Encoding(false));
        }

        if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException($"{displayName} 是一个链接文件，网关不会写入它。请改用实际文件。");
        }

        if (new FileInfo(fullPath).Length > MaximumConfigBytes)
        {
            throw new InvalidDataException($"{displayName} 超过 4 MiB 上限，无法修改。");
        }

        var bytes = ReadBounded(fullPath, MaximumConfigBytes, displayName);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }))
        {
            throw new InvalidDataException($"{displayName} 编码不受支持，请改用 UTF-8 编码。");
        }

        var hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        try
        {
            var content = hasBom ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes.AsSpan();
            var text = StrictUtf8.GetString(content);
            return new(fullPath, text, Convert.ToHexString(SHA256.HashData(bytes)), new UTF8Encoding(hasBom));
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException($"{displayName} 不是有效的 UTF-8 文件，请检查文件编码。", exception);
        }
    }

    public static void AtomicWrite(Utf8ConfigFileSnapshot snapshot, string text, string displayName, string tempFilePrefix)
    {
        var directory = Path.GetDirectoryName(snapshot.Path)
            ?? throw new InvalidOperationException($"{displayName} 配置文件路径无效。");
        Directory.CreateDirectory(directory);

        var temp = Path.Combine(directory, "." + tempFilePrefix + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, snapshot.Encoding))
            {
                writer.Write(text);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            var exists = File.Exists(snapshot.Path);
            if (snapshot.Hash == "missing"
                    ? exists
                    : !exists || !string.Equals(
                        Convert.ToHexString(SHA256.HashData(ReadBounded(snapshot.Path, MaximumConfigBytes, displayName))),
                        snapshot.Hash,
                        StringComparison.Ordinal))
            {
                throw new IOException($"{displayName} 在保存前被其他程序修改，请刷新后再试。");
            }

            File.Move(temp, snapshot.Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public static void EnsureNotReparsePoint(string path, string message)
    {
        if (IsReparsePoint(path)) throw new UnauthorizedAccessException(message);
    }

    public static byte[] ReadBounded(string path, int maximumBytes, string displayName)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024, FileOptions.SequentialScan);
        if (input.Length > maximumBytes)
        {
            throw new InvalidDataException($"{displayName} 超过 {maximumBytes:N0} 字节上限，无法修改。");
        }

        using var output = new MemoryStream((int)input.Length);
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (output.Length + read > maximumBytes)
            {
                throw new InvalidDataException($"{displayName} 超过 {maximumBytes:N0} 字节上限，无法修改。");
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
