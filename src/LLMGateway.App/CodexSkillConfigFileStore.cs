using System.Text;
using LLMGateway.Core;

namespace LLMGateway.App;

public sealed record CodexSkillConfigSnapshot(string Path, string? Text, string Hash, Encoding Encoding);

/// <summary>Preserving, compare-before-write access to the user's Codex config.toml.</summary>
public sealed class CodexSkillConfigFileStore
{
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
                if (string.IsNullOrWhiteSpace(profile)) throw new InvalidOperationException("找不到 Windows 用户目录。");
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
        var gate = Utf8ConfigFileIo.GetLock(path);
        gate.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Read();
            if (!string.Equals(snapshot.Hash, expectedHash, StringComparison.Ordinal))
                throw new IOException("config.toml 已被其他程序修改，请刷新后再试。");
            var updated = CodexSkillConfigEditor.SetEnabled(snapshot.Text, skillDirectory, manifestPath, enabled);
            if (string.Equals(updated, snapshot.Text, StringComparison.Ordinal)) return snapshot;
            var fileSnapshot = new Utf8ConfigFileSnapshot(snapshot.Path, snapshot.Text, snapshot.Hash, snapshot.Encoding);
            Utf8ConfigFileIo.AtomicWrite(fileSnapshot, updated, "config.toml", "config.toml");
            return Read();
        }
        finally { gate.Release(); }
    }

    private CodexSkillConfigSnapshot Read()
    {
        var file = Utf8ConfigFileIo.Read(ConfigPath, "config.toml");
        return new(file.Path, file.Text, file.Hash, file.Encoding);
    }
}
