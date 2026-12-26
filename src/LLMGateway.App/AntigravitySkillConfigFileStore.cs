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
    Encoding Encoding,
    string? LinkedSkillsTarget = null,
    bool CanMigrateToPerSkillEntries = false,
    bool CanRestoreGlobalSkillsLink = false,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? OverrideLocationsBySkill = null,
    string? UserProfileDirectory = null);

public sealed record AntigravityPerSkillMigrationPreview(
    string ExpectedHash,
    string TargetSkillsRoot,
    string GeminiSkillsDirectory,
    string ManifestPath,
    IReadOnlyList<string> AddedEntryPaths,
    IReadOnlyList<string> ExcludedSkills,
    IReadOnlyList<string> RemovedExcludes,
    int PreservedEntryCount);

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

    public Task<AntigravityPerSkillMigrationPreview> PreviewMigrateToPerSkillEntriesAsync(
        string agentsSkillsRoot,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => PreviewMigrateToPerSkillEntries(agentsSkillsRoot, cancellationToken), cancellationToken);

    public Task<AntigravitySkillConfigSnapshot> MigrateToPerSkillEntriesAsync(
        string agentsSkillsRoot,
        string expectedHash,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => MigrateToPerSkillEntries(agentsSkillsRoot, expectedHash, cancellationToken), cancellationToken);

    public Task<AntigravitySkillConfigSnapshot> RestoreGlobalSkillsLinkAsync(
        string agentsSkillsRoot,
        string expectedHash,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => RestoreGlobalSkillsLink(agentsSkillsRoot, expectedHash, cancellationToken), cancellationToken);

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
                enabled,
                snapshot.GeminiSkillsDirectory,
                snapshot.UserProfileDirectory);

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

    private AntigravityPerSkillMigrationPreview PreviewMigrateToPerSkillEntries(
        string agentsSkillsRoot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = Read(agentsSkillsRoot, cancellationToken);
        if (!snapshot.CanMigrateToPerSkillEntries)
        {
            throw new InvalidOperationException("当前 ~/.gemini/config/skills 不是指向 ~/.agents/skills 的整目录联接，无需迁移。");
        }

        var fullRoot = NormalizePath(agentsSkillsRoot);
        var discovered = EnumerateSkillDirectories(fullRoot, cancellationToken);
        var result = AntigravitySkillConfigEditor.BuildPerSkillMigration(
            snapshot.Text,
            snapshot.GeminiConfigDirectory,
            snapshot.GeminiSkillsDirectory,
            fullRoot,
            discovered,
            snapshot.UserProfileDirectory);

        return new AntigravityPerSkillMigrationPreview(
            snapshot.Hash,
            fullRoot,
            snapshot.GeminiSkillsDirectory,
            snapshot.ManifestPath,
            result.AddedEntryPaths,
            result.ExcludedSkills,
            result.RemovedExcludes,
            result.PreservedEntryCount);
    }

    private AntigravitySkillConfigSnapshot MigrateToPerSkillEntries(
        string agentsSkillsRoot,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("仅支持在 Windows 上切换 Antigravity NTFS 联接。");
        }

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

            var fullRoot = NormalizePath(agentsSkillsRoot);
            if (!Directory.Exists(fullRoot))
            {
                throw new DirectoryNotFoundException($"找不到共享技能目录：{fullRoot}");
            }

            var geminiSkillsDir = snapshot.GeminiSkillsDirectory;
            var junction = SkillMappingNativeFileSystem.ReadJunction(geminiSkillsDir);
            if (!SkillMappingNativeFileSystem.PathsEqual(junction.Target, fullRoot))
            {
                throw new InvalidOperationException("~/.gemini/config/skills 联接的目标不是当前 ~/.agents/skills，已拒绝修改。");
            }

            var discovered = EnumerateSkillDirectories(fullRoot, cancellationToken);
            var migration = AntigravitySkillConfigEditor.BuildPerSkillMigration(
                snapshot.Text,
                snapshot.GeminiConfigDirectory,
                geminiSkillsDir,
                fullRoot,
                discovered,
                snapshot.UserProfileDirectory);

            var originalFile = new Utf8ConfigFileSnapshot(snapshot.ManifestPath, snapshot.Text, snapshot.Hash, snapshot.Encoding);
            var manifestWritten = false;
            var junctionRemoved = false;

            try
            {
                // Step 1: persist per-skill entries before removing the directory junction.
                Utf8ConfigFileIo.AtomicWrite(originalFile, migration.UpdatedManifestText, "skills.json", "skills.json");
                manifestWritten = true;

                var postWriteFile = Utf8ConfigFileIo.Read(manifestPath, "skills.json");
                if (!string.Equals(postWriteFile.Text, migration.UpdatedManifestText, StringComparison.Ordinal))
                {
                    throw new IOException("写入 Antigravity skills.json 后内容校验不一致，已取消解除联接。");
                }

                // Step 2: remove only the junction itself (non-recursive).
                SkillMappingNativeFileSystem.RemoveJunction(geminiSkillsDir, junction.Identity, junction.Target);
                junctionRemoved = true;

                // Step 3: create an empty regular folder so Antigravity sees a clean discovery root.
                Directory.CreateDirectory(geminiSkillsDir);
                if (Utf8ConfigFileIo.IsReparsePoint(geminiSkillsDir))
                {
                    throw new IOException("重建后的 ~/.gemini/config/skills 仍是链接目录。");
                }

                return Read(fullRoot, cancellationToken);
            }
            catch
            {
                if (junctionRemoved)
                {
                    try
                    {
                        if (!Directory.Exists(geminiSkillsDir))
                        {
                            SkillMappingNativeFileSystem.CreateJunction(geminiSkillsDir, junction.Target);
                        }
                    }
                    catch
                    {
                    }
                }

                if (manifestWritten)
                {
                    try
                    {
                        var currentFile = Utf8ConfigFileIo.Read(manifestPath, "skills.json");
                        if (snapshot.Text is null)
                        {
                            if (File.Exists(manifestPath) &&
                                string.Equals(currentFile.Text, migration.UpdatedManifestText, StringComparison.Ordinal))
                            {
                                File.Delete(manifestPath);
                            }
                        }
                        else if (string.Equals(currentFile.Text, migration.UpdatedManifestText, StringComparison.Ordinal))
                        {
                            Utf8ConfigFileIo.AtomicWrite(currentFile, snapshot.Text, "skills.json", "skills.json");
                        }
                    }
                    catch
                    {
                    }
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private AntigravitySkillConfigSnapshot RestoreGlobalSkillsLink(
        string agentsSkillsRoot,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("仅支持在 Windows 上恢复 Antigravity NTFS 联接。");
        }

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

            if (snapshot.IsGlobalSkillsLinked)
            {
                return snapshot;
            }

            var fullRoot = NormalizePath(agentsSkillsRoot);
            if (!Directory.Exists(fullRoot) || Utf8ConfigFileIo.IsReparsePoint(fullRoot))
            {
                throw new InvalidOperationException("共享技能目录 ~/.agents/skills 不存在或是链接目录，无法恢复整目录联接。");
            }

            var geminiSkillsDir = snapshot.GeminiSkillsDirectory;
            var hadEmptyDirectory = false;
            if (Directory.Exists(geminiSkillsDir) || File.Exists(geminiSkillsDir))
            {
                if (!IsEmptyNormalDirectory(geminiSkillsDir))
                {
                    throw new InvalidOperationException("~/.gemini/config/skills 不为空或不是普通目录，为保护现有文件已拒绝恢复整目录联接。");
                }
                hadEmptyDirectory = true;
            }

            var discovered = EnumerateSkillDirectories(fullRoot, cancellationToken);
            var restoredManifest = AntigravitySkillConfigEditor.BuildRestoreLinkedDirectoryManifest(
                snapshot.Text,
                snapshot.GeminiConfigDirectory,
                geminiSkillsDir,
                fullRoot,
                discovered,
                snapshot.UserProfileDirectory);

            string? createdJunctionIdentity = null;
            try
            {
                // Step 1: restore the directory junction before removing plain per-skill entries.
                if (hadEmptyDirectory)
                {
                    Directory.Delete(geminiSkillsDir, recursive: false);
                }

                SkillMappingNativeFileSystem.CreateJunction(geminiSkillsDir, fullRoot);
                var createdJunction = SkillMappingNativeFileSystem.ReadJunction(geminiSkillsDir);
                createdJunctionIdentity = createdJunction.Identity;
                if (!SkillMappingNativeFileSystem.PathsEqual(createdJunction.Target, fullRoot))
                {
                    throw new IOException("重建后的 ~/.gemini/config/skills 联接目标校验失败。");
                }

                // Step 2: update skills.json to drop plain shared entries and persist disabled excludes.
                var originalFile = new Utf8ConfigFileSnapshot(snapshot.ManifestPath, snapshot.Text, snapshot.Hash, snapshot.Encoding);
                Utf8ConfigFileIo.AtomicWrite(originalFile, restoredManifest, "skills.json", "skills.json");
                return Read(fullRoot, cancellationToken);
            }
            catch
            {
                if (createdJunctionIdentity is not null)
                {
                    try
                    {
                        SkillMappingNativeFileSystem.RemoveJunction(geminiSkillsDir, createdJunctionIdentity, fullRoot);
                    }
                    catch
                    {
                    }
                }

                if (hadEmptyDirectory && !Directory.Exists(geminiSkillsDir) && !File.Exists(geminiSkillsDir))
                {
                    try
                    {
                        Directory.CreateDirectory(geminiSkillsDir);
                    }
                    catch
                    {
                    }
                }

                throw;
            }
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
        var geminiSkillsDir = GeminiSkillsDirectory;
        var (isLinked, linkedTarget, isDirectJunction) = DetectGlobalSkillsLink(geminiSkillsDir, agentsSkillsRoot);
        var directFolders = isLinked
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : ReadChildDirectoryNames(geminiSkillsDir, cancellationToken);
        var (cliOverrides, overrideLocations) = DetectOverrideLocations(geminiRoot, cancellationToken);

        var canMigrate = OperatingSystem.IsWindows() && isDirectJunction;
        var canRestore = OperatingSystem.IsWindows() &&
            !isLinked &&
            Directory.Exists(agentsSkillsRoot) &&
            !Utf8ConfigFileIo.IsReparsePoint(agentsSkillsRoot) &&
            (!Directory.Exists(geminiSkillsDir) && !File.Exists(geminiSkillsDir) || IsEmptyNormalDirectory(geminiSkillsDir));

        string? userProfile = null;
        try
        {
            var raw = _userProfileProvider();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                userProfile = NormalizePath(raw);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
        }

        return new AntigravitySkillConfigSnapshot(
            file.Path,
            configDir,
            geminiSkillsDir,
            isLinked,
            directFolders,
            cliOverrides,
            file.Text,
            file.Hash,
            file.Encoding,
            linkedTarget,
            canMigrate,
            canRestore,
            overrideLocations,
            userProfile);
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

    private static (bool IsLinked, string? Target, bool IsDirectJunction) DetectGlobalSkillsLink(
        string geminiSkillsDir,
        string agentsSkillsRoot)
    {
        try
        {
            if (!Directory.Exists(geminiSkillsDir)) return (false, null, false);
            var expected = NormalizePath(agentsSkillsRoot);
            if (string.Equals(NormalizePath(geminiSkillsDir), expected, StringComparison.OrdinalIgnoreCase))
                return (true, expected, false);

            if (OperatingSystem.IsWindows())
            {
                var attrs = SkillMappingNativeFileSystem.TryGetAttributes(geminiSkillsDir);
                if (attrs is not null &&
                    (attrs.Value & FileAttributes.Directory) != 0 &&
                    (attrs.Value & FileAttributes.ReparsePoint) != 0)
                {
                    try
                    {
                        var junction = SkillMappingNativeFileSystem.ReadJunction(geminiSkillsDir);
                        if (SkillMappingNativeFileSystem.PathsEqual(junction.Target, expected))
                            return (true, NormalizePath(junction.Target), true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
                    {
                    }
                }
            }

            var info = new DirectoryInfo(geminiSkillsDir);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null &&
                string.Equals(NormalizePath(target.FullName), expected, StringComparison.OrdinalIgnoreCase))
            {
                return (true, NormalizePath(target.FullName), false);
            }

            return (false, null, false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, null, false);
        }
    }

    private static bool IsEmptyNormalDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path) || Utf8ConfigFileIo.IsReparsePoint(path)) return false;
            return !Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> EnumerateSkillDirectories(string root, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        if (!Directory.Exists(root)) return results;
        foreach (var child in Directory.EnumerateDirectories(root).Take(MaximumFolderScan))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.GetFileName(child).StartsWith(".llmgateway-import-", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if (File.Exists(Path.Combine(child, "SKILL.md")))
                {
                    results.Add(NormalizePath(child));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
        return results;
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

    private static (HashSet<string> Names, Dictionary<string, IReadOnlyList<string>> Locations) DetectOverrideLocations(
        string? geminiRoot,
        CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(geminiRoot) || !Directory.Exists(geminiRoot))
        {
            return (names, new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase));
        }

        var roots = new (string Relative, string Label)[]
        {
            (Path.Combine("antigravity", "skills"), "~/.gemini/antigravity/skills"),
            (Path.Combine("antigravity-cli", "skills"), "~/.gemini/antigravity-cli/skills"),
            ("skills", "~/.gemini/skills"),
        };

        foreach (var (relative, label) in roots)
        {
            foreach (var name in ReadChildDirectoryNames(Path.Combine(geminiRoot, relative), cancellationToken))
            {
                names.Add(name);
                if (!map.TryGetValue(name, out var list))
                {
                    list = new List<string>();
                    map[name] = list;
                }
                if (!list.Contains(label, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(label);
                }
            }
        }

        var result = map.ToDictionary(
            static pair => pair.Key,
            static pair => (IReadOnlyList<string>)pair.Value.ToArray(),
            StringComparer.OrdinalIgnoreCase);
        return (names, result);
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
