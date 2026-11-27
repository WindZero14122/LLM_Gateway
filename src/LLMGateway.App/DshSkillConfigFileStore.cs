using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.App;

/// <summary>
/// Bounded read/write store for DSH Rank-400 (%DSH_HOME%/skills) disable stubs.
/// Never overwrites or removes non-managed user skills or junctions.
/// </summary>
public sealed class DshSkillConfigFileStore
{
    private const int MaximumScannedEntries = 1_000;
    private const int MaximumManifestBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly Func<string?> _userProfileProvider;
    private readonly Func<string?> _dshHomeProvider;
    private readonly Func<string?> _dshAgentsHomeProvider;

    public DshSkillConfigFileStore()
        : this(
            () => Environment.GetEnvironmentVariable("USERPROFILE"),
            () => Environment.GetEnvironmentVariable("DSH_HOME"),
            () => Environment.GetEnvironmentVariable("DSH_AGENTS_HOME")) { }

    internal DshSkillConfigFileStore(
        Func<string?> userProfileProvider,
        Func<string?> dshHomeProvider,
        Func<string?>? dshAgentsHomeProvider = null)
    {
        _userProfileProvider = userProfileProvider ?? throw new ArgumentNullException(nameof(userProfileProvider));
        _dshHomeProvider = dshHomeProvider ?? throw new ArgumentNullException(nameof(dshHomeProvider));
        _dshAgentsHomeProvider = dshAgentsHomeProvider ?? (() => null);
    }

    public string DshHomePath
    {
        get
        {
            var configured = _dshHomeProvider();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured.Trim()));
            }

            var profile = _userProfileProvider();
            if (string.IsNullOrWhiteSpace(profile))
            {
                throw new InvalidOperationException("找不到 Windows 用户目录，无法定位 .dsh。");
            }

            return Path.GetFullPath(Path.Combine(profile, ".dsh"));
        }
    }

    public string DshSkillsPath => Path.GetFullPath(Path.Combine(DshHomePath, "skills"));

    public Task<DshSkillRootSnapshot> ReadAsync(string agentsSkillsRoot, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(agentsSkillsRoot, cancellationToken), cancellationToken);

    public Task<DshSkillRootSnapshot> SetEnabledAsync(
        string agentsSkillsRoot,
        string skillDirectory,
        string skillName,
        bool enabled,
        string expectedHash,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => SetEnabled(agentsSkillsRoot, skillDirectory, skillName, enabled, expectedHash, cancellationToken), cancellationToken);

    private DshSkillRootSnapshot SetEnabled(
        string agentsSkillsRoot,
        string skillDirectory,
        string skillName,
        bool enabled,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        if (!DshSkillConfigEditor.IsValidDshSkillName(skillName))
        {
            throw new InvalidOperationException("DSH 仅支持小写 kebab-case 技能名。");
        }

        var dshSkillsPath = DshSkillsPath;
        var gate = Utf8ConfigFileIo.GetLock(dshSkillsPath);
        gate.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Read(agentsSkillsRoot, cancellationToken);
            if (!snapshot.IsAvailable)
            {
                throw new InvalidOperationException(snapshot.Error ?? "DSH 技能目录不可写。");
            }

            if (!string.Equals(snapshot.Hash, expectedHash, StringComparison.Ordinal))
            {
                throw new IOException("DSH 技能目录在保存前已被修改，请刷新后再试。");
            }

            if (!string.IsNullOrWhiteSpace(snapshot.AgentsHomeMismatch))
            {
                throw new InvalidOperationException($"环境变量 DSH_AGENTS_HOME 指向 {snapshot.AgentsHomeMismatch}，请先解除重定向。");
            }

            var normalizedName = skillName.Trim();
            var unmanaged = snapshot.Entries.Where(entry =>
                string.Equals(entry.SkillName, normalizedName, StringComparison.Ordinal) &&
                !entry.IsManagedStub).ToArray();
            if (unmanaged.Length > 0)
            {
                throw new InvalidOperationException("%DSH_HOME%\\skills 中存在同名非托管技能，已跳过更改。");
            }

            var managed = snapshot.Entries.Where(entry =>
                string.Equals(entry.SkillName, normalizedName, StringComparison.Ordinal) &&
                entry.IsManagedStub).ToArray();
            if (managed.Length > 1)
            {
                throw new InvalidOperationException("%DSH_HOME%\\skills 中存在多个重复的禁用占位目录，请先清理。");
            }

            var targetDir = Path.GetFullPath(Path.Combine(dshSkillsPath, normalizedName));
            if (!string.Equals(Path.GetDirectoryName(targetDir), dshSkillsPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("目标 DSH 技能路径越界。");
            }

            if (enabled)
            {
                if (managed.Length == 0 && !Directory.Exists(targetDir))
                {
                    return snapshot;
                }

                var stubEntry = managed.Length == 1
                    ? managed[0]
                    : snapshot.Entries.FirstOrDefault(e => e.IsDirectory && string.Equals(e.FullPath, targetDir, StringComparison.OrdinalIgnoreCase));
                if (stubEntry is null || !stubEntry.IsManagedStub || !stubEntry.IsCleanStubDirectory || stubEntry.IsReparsePoint)
                {
                    throw new InvalidOperationException("%DSH_HOME%\\skills 中的同名目录非网关托管占位或包含额外文件，已保护并取消删除。");
                }

                DeleteVerifiedStubDirectory(stubEntry.FullPath, normalizedName);
            }
            else
            {
                if (managed.Length == 1)
                {
                    return snapshot;
                }

                if (Directory.Exists(targetDir) || File.Exists(targetDir))
                {
                    throw new IOException("%DSH_HOME%\\skills 中已存在同名目录或文件，为避免覆盖已停止操作。");
                }

                EnsureWritableDshSkillsDirectory(dshSkillsPath);
                WriteVerifiedStubDirectory(targetDir, normalizedName, skillDirectory);
            }

            return Read(agentsSkillsRoot, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private DshSkillRootSnapshot Read(string agentsSkillsRoot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var agentsHomeMismatch = ResolveAgentsHomeMismatch(agentsSkillsRoot);
        var dshHome = DshHomePath;
        var dshSkillsPath = DshSkillsPath;

        try
        {
            if (Directory.Exists(dshHome) && Utf8ConfigFileIo.IsReparsePoint(dshHome))
            {
                return new(dshSkillsPath, "invalid", false, "%DSH_HOME% 目录是链接路径，网关不会写入其内容。", Array.Empty<DshSkillDirectoryEntry>(), agentsHomeMismatch);
            }

            if (Directory.Exists(dshSkillsPath) && Utf8ConfigFileIo.IsReparsePoint(dshSkillsPath))
            {
                return new(dshSkillsPath, "invalid", false, "%DSH_HOME%\\skills 是链接目录，网关不会写入其内容。", Array.Empty<DshSkillDirectoryEntry>(), agentsHomeMismatch);
            }

            if (!Directory.Exists(dshSkillsPath))
            {
                var emptyHash = ComputeSnapshotHash(dshSkillsPath, Array.Empty<DshSkillDirectoryEntry>());
                return new(dshSkillsPath, emptyHash, true, null, Array.Empty<DshSkillDirectoryEntry>(), agentsHomeMismatch);
            }

            var entries = new List<DshSkillDirectoryEntry>();
            foreach (var childPath in Directory.EnumerateFileSystemEntries(dshSkillsPath).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).Take(MaximumScannedEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(childPath);
                if (string.Equals(name, ".system", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".llmgateway-dsh-stub-", StringComparison.OrdinalIgnoreCase)) continue;

                var attributes = File.GetAttributes(childPath);
                var isReparse = (attributes & FileAttributes.ReparsePoint) != 0;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;

                if (isDirectory)
                {
                    entries.Add(InspectDirectoryEntry(childPath, name, isReparse));
                }
                else if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    entries.Add(InspectFlatMarkdownEntry(childPath, name, isReparse));
                }
            }

            var hash = ComputeSnapshotHash(dshSkillsPath, entries);
            return new(dshSkillsPath, hash, true, null, entries, agentsHomeMismatch);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(dshSkillsPath, "error", false, "读取 DSH 技能目录失败：" + exception.Message, Array.Empty<DshSkillDirectoryEntry>(), agentsHomeMismatch);
        }
    }

    private string? ResolveAgentsHomeMismatch(string agentsSkillsRoot)
    {
        var overrideAgents = _dshAgentsHomeProvider();
        if (string.IsNullOrWhiteSpace(overrideAgents)) return null;

        try
        {
            var resolvedOverride = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(Environment.ExpandEnvironmentVariables(overrideAgents.Trim()), "skills")));
            var expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(agentsSkillsRoot));
            return string.Equals(resolvedOverride, expected, StringComparison.OrdinalIgnoreCase)
                ? null
                : resolvedOverride;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return overrideAgents.Trim();
        }
    }

    private static DshSkillDirectoryEntry InspectDirectoryEntry(string directory, string entryName, bool isReparse)
    {
        var manifest = Path.Combine(directory, "SKILL.md");
        if (!File.Exists(manifest))
        {
            return new(entryName, directory, true, isReparse, null, false, false);
        }

        if (!isReparse && Utf8ConfigFileIo.IsReparsePoint(manifest))
        {
            return new(entryName, directory, true, true, null, false, false, "SKILL.md 是链接文件。");
        }

        var (skillName, isManagedStub, error) = ReadSkillManifestMarker(manifest);
        var isCleanStub = false;
        if (!isReparse && isManagedStub)
        {
            var children = Directory.EnumerateFileSystemEntries(directory).Take(2).ToArray();
            isCleanStub = children.Length == 1 &&
                          string.Equals(Path.GetFileName(children[0]), "SKILL.md", StringComparison.OrdinalIgnoreCase);
        }

        return new(entryName, directory, true, isReparse, skillName, isManagedStub && !isReparse, isCleanStub, error);
    }

    private static DshSkillDirectoryEntry InspectFlatMarkdownEntry(string filePath, string entryName, bool isReparse)
    {
        var (skillName, _, error) = ReadSkillManifestMarker(filePath);
        return new(entryName, filePath, false, isReparse, skillName, false, false, error);
    }

    private static (string? SkillName, bool IsManagedStub, string? Error) ReadSkillManifestMarker(string manifestPath)
    {
        try
        {
            var info = new FileInfo(manifestPath);
            if (info.Length > MaximumManifestBytes) return (null, false, "文件过大");
            var bytes = Utf8ConfigFileIo.ReadBounded(manifestPath, MaximumManifestBytes, Path.GetFileName(manifestPath));
            var hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var text = StrictUtf8.GetString(hasBom ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes);
            DshSkillConfigEditor.TryParseManagedStub(text, out var skillName, out var isManaged);
            return (skillName, isManaged, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DecoderFallbackException or InvalidDataException)
        {
            return (null, false, exception.Message);
        }
    }

    private void EnsureWritableDshSkillsDirectory(string dshSkillsPath)
    {
        var profile = _userProfileProvider();
        if (!string.IsNullOrWhiteSpace(profile) && Directory.Exists(profile))
        {
            Utf8ConfigFileIo.EnsureNotReparsePoint(profile, "用户目录是链接路径，已拒绝写入。");
        }

        var dshHome = DshHomePath;
        if (Directory.Exists(dshHome))
        {
            Utf8ConfigFileIo.EnsureNotReparsePoint(dshHome, "%DSH_HOME% 是链接目录，已拒绝写入。");
        }
        else
        {
            Directory.CreateDirectory(dshHome);
        }

        if (Directory.Exists(dshSkillsPath))
        {
            Utf8ConfigFileIo.EnsureNotReparsePoint(dshSkillsPath, "%DSH_HOME%\\skills 是链接目录，已拒绝写入。");
        }
        else
        {
            Directory.CreateDirectory(dshSkillsPath);
        }
    }

    private static void WriteVerifiedStubDirectory(string targetDir, string skillName, string sourceSkillDirectory)
    {
        var skillsDir = Path.GetDirectoryName(targetDir) ?? throw new InvalidOperationException("DSH 技能根目录无效。");
        var stagingParent = Path.GetDirectoryName(skillsDir) ?? skillsDir;
        var staging = Path.Combine(stagingParent, ".llmgateway-dsh-stub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var manifestPath = Path.Combine(staging, "SKILL.md");
            var content = DshSkillConfigEditor.BuildDisableStubManifest(skillName, sourceSkillDirectory);
            using (var stream = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            Directory.Move(staging, targetDir);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch { }
            }
        }
    }

    private static void DeleteVerifiedStubDirectory(string stubDirectory, string expectedSkillName)
    {
        Utf8ConfigFileIo.EnsureNotReparsePoint(stubDirectory, "DSH 占位目录已变为链接，已中止删除。");
        var children = Directory.EnumerateFileSystemEntries(stubDirectory).Take(2).ToArray();
        if (children.Length != 1 || !string.Equals(Path.GetFileName(children[0]), "SKILL.md", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("DSH 占位目录内包含非托管文件，已中止删除。");
        }

        var manifest = children[0];
        Utf8ConfigFileIo.EnsureNotReparsePoint(manifest, "DSH 占位 SKILL.md 已变为链接，已中止删除。");
        var (skillName, isManaged, error) = ReadSkillManifestMarker(manifest);
        if (!isManaged || !string.Equals(skillName, expectedSkillName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(error ?? "DSH 占位文件内容已变化，已中止删除。");
        }

        File.Delete(manifest);
        Directory.Delete(stubDirectory, recursive: false);
    }

    private static string ComputeSnapshotHash(string rootPath, IReadOnlyList<DshSkillDirectoryEntry> entries)
    {
        var builder = new StringBuilder();
        builder.Append(rootPath).Append('\n');
        foreach (var entry in entries)
        {
            builder.Append(entry.EntryName).Append('|')
                .Append(entry.IsDirectory ? 'D' : 'F').Append('|')
                .Append(entry.IsReparsePoint ? 'L' : 'R').Append('|')
                .Append(entry.SkillName ?? string.Empty).Append('|')
                .Append(entry.IsManagedStub ? 'M' : 'U').Append('|')
                .Append(entry.IsCleanStubDirectory ? 'C' : 'N').Append('|')
                .Append(entry.Error ?? string.Empty).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }
}
