using System.Text;
using LLMGateway.Core;

namespace LLMGateway.App;

public sealed record AntigravitySkillConfigSnapshot(
    string ManifestPath,
    string GeminiConfigDirectory,
    string GeminiSkillsDirectory,
    bool IsGlobalSkillsLinked,
    IReadOnlySet<string> DirectGlobalSkillFolders,
    IReadOnlySet<string> CliOverrideFolders,
    string? Text,
    string Hash,
    Encoding Encoding);

/// <summary>Preserving, compare-before-write access to Antigravity ~/.gemini/config/skills.json.</summary>
public sealed class AntigravitySkillConfigFileStore
{
    private const int MaximumFolderScan = 2_000;
    private readonly Func<string?> _userProfileProvider;
    private readonly Func<string?>? _geminiConfigDirProvider;

    public AntigravitySkillConfigFileStore()
        : this(() => Environment.GetEnvironmentVariable("USERPROFILE"), null) { }

    internal AntigravitySkillConfigFileStore(
        Func<string?> userProfileProvider,
        Func<string?>? geminiConfigDirProvider = null)
    {
        _userProfileProvider = userProfileProvider ?? throw new ArgumentNullException(nameof(userProfileProvider));
        _geminiConfigDirProvider = geminiConfigDirProvider;
    }

    public string GeminiConfigDirectory
    {
        get
        {
            var overrideDir = _geminiConfigDirProvider?.Invoke();
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(overrideDir.Trim()));
            }

            return Path.GetFullPath(Path.Combine(ResolveUserProfile(), ".gemini", "config"));
        }
    }

    public string ManifestPath => Path.GetFullPath(Path.Combine(GeminiConfigDirectory, "skills.json"));

    public string GeminiSkillsDirectory => Path.GetFullPath(Path.Combine(GeminiConfigDirectory, "skills"));

    public Task<AntigravitySkillConfigSnapshot> ReadAsync(string agentsSkillsRoot, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(agentsSkillsRoot, cancellationToken), cancellationToken);

    public Task<AntigravitySkillConfigSnapshot> SetEnabledAsync(
        string agentsSkillsRoot,
        string skillDirectory,
        string directoryName,
        bool enabled,
        string expectedHash,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => SetEnabled(agentsSkillsRoot, skillDirectory, directoryName, enabled, expectedHash, cancellationToken), cancellationToken);

    private AntigravitySkillConfigSnapshot SetEnabled(
        string agentsSkillsRoot,
        string skillDirectory,
        string directoryName,
        bool enabled,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        var manifestPath = ManifestPath;
        var gate = Utf8ConfigFileIo.GetLock(manifestPath);
        gate.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureWritableConfigChain();

            var snapshot = Read(agentsSkillsRoot, cancellationToken);
            if (!string.Equals(snapshot.Hash, expectedHash, StringComparison.Ordinal))
            {
                throw new IOException("Antigravity skills.json 已被其他程序修改，请刷新后再试。");
            }

            var updated = AntigravitySkillConfigEditor.SetEnabled(
                snapshot.Text,
                snapshot.GeminiConfigDirectory,
                agentsSkillsRoot,
                skillDirectory,
                directoryName,
                snapshot.IsGlobalSkillsLinked,
                snapshot.DirectGlobalSkillFolders.Contains(directoryName),
                enabled);

            if (string.Equals(updated, snapshot.Text ?? string.Empty, StringComparison.Ordinal) ||
                (snapshot.Text is null && string.IsNullOrEmpty(updated)))
            {
                return snapshot;
            }

            var fileSnapshot = new Utf8ConfigFileSnapshot(snapshot.ManifestPath, snapshot.Text, snapshot.Hash, snapshot.Encoding);
            Utf8ConfigFileIo.AtomicWrite(fileSnapshot, updated, "skills.json", "skills.json");
            return Read(agentsSkillsRoot, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private AntigravitySkillConfigSnapshot Read(string agentsSkillsRoot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configDir = GeminiConfigDirectory;
        var geminiRoot = Directory.GetParent(configDir)?.FullName;
        if (!string.IsNullOrEmpty(geminiRoot) && Utf8ConfigFileIo.IsReparsePoint(geminiRoot))
        {
            throw new UnauthorizedAccessException(".gemini 目录是链接文件，网关不会读写其配置。");
        }
        Utf8ConfigFileIo.EnsureNotReparsePoint(configDir, ".gemini\\config 是链接目录，网关不会写入其配置。");

        var manifest = ManifestPath;
        var file = Utf8ConfigFileIo.Read(manifest, "skills.json");
        var isLinked = DetectGlobalSkillsLinked(GeminiSkillsDirectory, agentsSkillsRoot);
        var directFolders = isLinked
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : ReadChildDirectoryNames(GeminiSkillsDirectory, cancellationToken);
        var cliOverrides = DetectCliOverrides(geminiRoot, cancellationToken);

        return new AntigravitySkillConfigSnapshot(
            file.Path,
            configDir,
            GeminiSkillsDirectory,
            isLinked,
            directFolders,
            cliOverrides,
            file.Text,
            file.Hash,
            file.Encoding);
    }

    private void EnsureWritableConfigChain()
    {
        var profile = _userProfileProvider();
        if (!string.IsNullOrWhiteSpace(profile) && Directory.Exists(profile))
        {
            Utf8ConfigFileIo.EnsureNotReparsePoint(profile, "用户目录是链接路径，已拒绝写入。");
        }

        var configDir = GeminiConfigDirectory;
        var geminiDir = Directory.GetParent(configDir)?.FullName;
        if (!string.IsNullOrEmpty(geminiDir))
        {
            if (Directory.Exists(geminiDir))
            {
                Utf8ConfigFileIo.EnsureNotReparsePoint(geminiDir, ".gemini 是链接目录，已拒绝写入。");
            }
            else
            {
                Directory.CreateDirectory(geminiDir);
            }
        }

        if (Directory.Exists(configDir))
        {
            Utf8ConfigFileIo.EnsureNotReparsePoint(configDir, ".gemini\\config 是链接目录，已拒绝写入。");
        }
        else
        {
            Directory.CreateDirectory(configDir);
        }
    }

    private string ResolveUserProfile()
    {
        var profile = _userProfileProvider();
        if (string.IsNullOrWhiteSpace(profile))
        {
            throw new InvalidOperationException("找不到 Windows 用户目录。");
        }
        return profile;
    }

    private static bool DetectGlobalSkillsLinked(string geminiSkillsDir, string agentsSkillsRoot)
    {
        try
        {
            if (!Directory.Exists(geminiSkillsDir)) return false;
            var expected = NormalizePath(agentsSkillsRoot);
            if (string.Equals(NormalizePath(geminiSkillsDir), expected, StringComparison.OrdinalIgnoreCase))
                return true;

            var info = new DirectoryInfo(geminiSkillsDir);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target is not null &&
                   string.Equals(NormalizePath(target.FullName), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static HashSet<string> ReadChildDirectoryNames(string directory, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(directory)) return names;
        try
        {
            foreach (var child in Directory.EnumerateDirectories(directory).Take(MaximumFolderScan))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(Path.Combine(child, "SKILL.md")))
                {
                    names.Add(Path.GetFileName(child));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        return names;
    }

    private static HashSet<string> DetectCliOverrides(string? geminiRoot, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(geminiRoot) || !Directory.Exists(geminiRoot)) return names;
        foreach (var relative in new[] { Path.Combine("antigravity-cli", "skills"), "skills" })
        {
            foreach (var name in ReadChildDirectoryNames(Path.Combine(geminiRoot, relative), cancellationToken))
            {
                names.Add(name);
            }
        }
        return names;
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
