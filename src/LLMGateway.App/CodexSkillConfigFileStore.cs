using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.App;

public sealed record CodexSkillConfigSnapshot(string Path, string? Text, string Hash, Encoding Encoding);

/// <summary>Preserving, compare-before-write access to the user's Codex config.toml.</summary>
public sealed class CodexSkillConfigFileStore
{
    private const int MaximumConfigBytes = 4 * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Func<string?> _userProfileProvider;
    private readonly Func<string?> _codexHomeProvider;

    public CodexSkillConfigFileStore()
        : this(() => Environment.GetEnvironmentVariable("USERPROFILE"), () => Environment.GetEnvironmentVariable("CODEX_HOME")) { }

    internal CodexSkillConfigFileStore(Func<string?> userProfileProvider, Func<string?> codexHomeProvider)
    {
        _userProfileProvider = userProfileProvider ?? throw new ArgumentNullException(nameof(userProfileProvider));
        _codexHomeProvider = codexHomeProvider ?? throw new ArgumentNullException(nameof(codexHomeProvider));
    }

    public string ConfigPath
    {
        get
        {
            var codexHome = _codexHomeProvider();
            if (string.IsNullOrWhiteSpace(codexHome))
            {
                var profile = _userProfileProvider();
                if (string.IsNullOrWhiteSpace(profile)) throw new InvalidOperationException("Windows 用户目录不可用。");
                codexHome = Path.Combine(profile, ".codex");
            }
            return Path.GetFullPath(Path.Combine(codexHome, "config.toml"));
        }
    }

    public Task<CodexSkillConfigSnapshot> ReadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(Read, cancellationToken);

    public Task<CodexSkillConfigSnapshot> SetEnabledAsync(
        string skillDirectory, string manifestPath, bool enabled, string expectedHash,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => SetEnabled(skillDirectory, manifestPath, enabled, expectedHash, cancellationToken), cancellationToken);

    private CodexSkillConfigSnapshot SetEnabled(
        string skillDirectory, string manifestPath, bool enabled, string expectedHash,
        CancellationToken cancellationToken)
    {
        var path = ConfigPath;
        var gate = PathLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        gate.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Read();
            if (!string.Equals(snapshot.Hash, expectedHash, StringComparison.Ordinal))
                throw new IOException("Codex config.toml 已被其他程序修改；请刷新状态后再切换。");
            var updated = CodexSkillConfigEditor.SetEnabled(snapshot.Text, skillDirectory, manifestPath, enabled);
            if (string.Equals(updated, snapshot.Text, StringComparison.Ordinal)) return snapshot;
            AtomicWrite(snapshot, updated);
            return Read();
        }
        finally { gate.Release(); }
    }

    private CodexSkillConfigSnapshot Read()
    {
        var path = ConfigPath;
        if (!File.Exists(path)) return new(path, null, "missing", new UTF8Encoding(false));
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Codex config.toml 是链接或重解析点，为保护目标配置已拒绝写入。");
        if (new FileInfo(path).Length > MaximumConfigBytes) throw new InvalidDataException("Codex config.toml 超过 4 MiB，拒绝修改。");
        var bytes = ReadBounded(path, MaximumConfigBytes);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }) || bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF }) || bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }))
            throw new InvalidDataException("Codex config.toml 使用了不支持的 UTF-16 / UTF-32 编码。");
        var hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        try
        {
            var content = hasBom ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes.AsSpan();
            var text = StrictUtf8.GetString(content);
            return new(path, text, Convert.ToHexString(SHA256.HashData(bytes)), new UTF8Encoding(hasBom));
        }
        catch (DecoderFallbackException exception) { throw new InvalidDataException("Codex config.toml 不是有效的 UTF-8 文件。", exception); }
    }

    private static void AtomicWrite(CodexSkillConfigSnapshot snapshot, string text)
    {
        var directory = Path.GetDirectoryName(snapshot.Path) ?? throw new InvalidOperationException("Codex 配置路径无效。");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".config.toml." + Guid.NewGuid().ToString("N") + ".tmp");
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
            if (snapshot.Hash == "missing" ? exists : !exists ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(ReadBounded(snapshot.Path, MaximumConfigBytes))), snapshot.Hash, StringComparison.Ordinal))
                throw new IOException("Codex config.toml 在写入前发生变化；已保留外部修改。");
            File.Move(temp, snapshot.Path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static byte[] ReadBounded(string path, int maximumBytes)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024, FileOptions.SequentialScan);
        if (input.Length > maximumBytes) throw new InvalidDataException("Codex config.toml 超过 4 MiB，拒绝修改。");
        using var output = new MemoryStream((int)input.Length);
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (output.Length + read > maximumBytes) throw new InvalidDataException("Codex config.toml 超过 4 MiB，拒绝修改。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
