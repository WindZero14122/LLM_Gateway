using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;
using Microsoft.VisualBasic.FileIO;

namespace LLMGateway.App;

public sealed record SkillListItem(
    string DirectoryName,
    string DirectoryPath,
    string? Name,
    string? DisplayName,
    string? Description,
    string? Error,
    string ManifestHash,
    bool HasUtf8Bom,
    bool DirectoryNameMatches,
    CodexSkillEnablementStatus CodexStatus,
    bool? CodexEnabled,
    HarnessSkillEnablement Antigravity,
    HarnessSkillEnablement Dsh,
    string? Version = null,
    HarnessSkillEnablement? MappedCodex = null,
    string? LibraryRevision = null,
    string? DirectoryIdentity = null,
    bool CodexUsesUnsupportedDirectorySelector = false)
{
    public string Title => DisplayName ?? Name ?? DirectoryName;
    public bool IsValid => Name is not null && Error is null;
    public bool CanEditManifest => !string.IsNullOrEmpty(ManifestHash);

    public HarnessSkillEnablement Codex =>
        MappedCodex ?? HarnessSkillEnablementConverter.FromCodex(
            new(CodexStatus, CodexEnabled, 0, CodexUsesUnsupportedDirectorySelector));

    public int EnabledHarnessCount =>
        (CodexEnabled == true ? 1 : 0) +
        (Antigravity.Enabled == true ? 1 : 0) +
        (Dsh.Enabled == true ? 1 : 0);

    public bool HasAnyHarnessIssue =>
        Codex.Status is HarnessSkillEnablementStatus.Shadowed or HarnessSkillEnablementStatus.Conflict or HarnessSkillEnablementStatus.InvalidConfiguration ||
        Antigravity.Status is HarnessSkillEnablementStatus.Shadowed or HarnessSkillEnablementStatus.Conflict or HarnessSkillEnablementStatus.InvalidConfiguration ||
        Dsh.Status is HarnessSkillEnablementStatus.Shadowed or HarnessSkillEnablementStatus.Conflict or HarnessSkillEnablementStatus.InvalidConfiguration;

    public string StatusSummary => Error ?? (!DirectoryNameMatches
        ? $"文件夹名与技能名（{Name}）不一致"
        : HasAnyHarnessIssue
            ? "部分 Harness 配置需要注意"
            : EnabledHarnessCount switch
            {
                3 => "Codex · Antigravity · DSH 已全部启用",
                0 => "Codex · Antigravity · DSH 已全部禁用",
                _ => $"已启用 {EnabledHarnessCount}/3 个 Harness",
            });

    public string ShortStatusBadge => !IsValid
        ? "需修复"
        : !DirectoryNameMatches
            ? "名称不一致"
            : HasAnyHarnessIssue
                ? (Dsh.Status == HarnessSkillEnablementStatus.Shadowed &&
                   CodexStatus is not (CodexSkillEnablementStatus.Conflict or CodexSkillEnablementStatus.InvalidConfiguration) &&
                   Antigravity.Status is not (HarnessSkillEnablementStatus.Conflict or HarnessSkillEnablementStatus.InvalidConfiguration)
                    ? "存在同名覆盖"
                    : "配置需要注意")
                : EnabledHarnessCount switch
                {
                    3 => "3/3 已启用",
                    0 => "全部已禁用",
                    _ => $"{EnabledHarnessCount}/3 已启用",
                };

    public string ResolveCodexStatusText(bool hasConfigSnapshot) =>
        (MappedCodex ?? HarnessSkillEnablementConverter.FromCodex(
            new(CodexStatus, CodexEnabled, 0, CodexUsesUnsupportedDirectorySelector), hasConfigSnapshot)).Message ?? string.Empty;

    public string ResolveHarnessStatusText(SkillHarnessKind harness, bool hasConfigSnapshot) => harness switch
    {
        SkillHarnessKind.Codex => ResolveCodexStatusText(hasConfigSnapshot),
        SkillHarnessKind.Antigravity => !hasConfigSnapshot
            ? "无法读取 Antigravity skills.json，状态未知。"
            : (Antigravity.Message ?? "使用 Antigravity 默认设置。"),
        SkillHarnessKind.Dsh => !hasConfigSnapshot
            ? "无法读取 DSH 技能目录，状态未知。"
            : (Dsh.Message ?? "已在 DSH 中启用。"),
        _ => string.Empty,
    };
}

public sealed record SkillFileEntry(string RelativePath, string Name, bool IsDirectory, long? Length);

/// <summary>Bounded filesystem management of user-level Agent Skills.</summary>
public sealed class LocalSkillStore
{
    public const int MaximumSkillDirectories = 500;
    public const int MaximumResourceFiles = 2_000;
    public const long MaximumImportedSkillBytes = 256L * 1024 * 1024;
    public const long MaximumResourcePreviewBytes = 256L * 1024;
    private const string StagingPrefix = ".llmgateway-import-";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Func<string?> _userProfileProvider;
    private readonly string? _customRoot;

    public LocalSkillStore() : this(() => Environment.GetEnvironmentVariable("USERPROFILE")) { }

    internal LocalSkillStore(Func<string?> userProfileProvider) =>
        _userProfileProvider = userProfileProvider ?? throw new ArgumentNullException(nameof(userProfileProvider));

    internal LocalSkillStore(string customRoot) : this() => _customRoot = SkillLibraryPath.Normalize(customRoot);

    public string SkillRootPath
    {
        get
        {
            if (_customRoot is not null) return _customRoot;
            var profile = _userProfileProvider();
            if (string.IsNullOrWhiteSpace(profile))
                throw new InvalidOperationException("无法获取当前 Windows 用户目录，找不到 .agents\\skills。");
            return Path.GetFullPath(Path.Combine(profile, ".agents", "skills"));
        }
    }

    public string PrepareRootForUserAction() => EnsureWritableRoot();

    public Task<IReadOnlyList<SkillListItem>> ListAsync(string? codexConfig, CancellationToken cancellationToken = default) =>
        ListAsync(codexConfig, null, null, cancellationToken);

    public Task<IReadOnlyList<SkillListItem>> ListAsync(
        string? codexConfig,
        AntigravitySkillConfigSnapshot? antigravityConfig,
        DshSkillRootSnapshot? dshSnapshot,
        CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SkillListItem>>(() => List(codexConfig, antigravityConfig, dshSnapshot, cancellationToken), cancellationToken);

    public Task<string> ReadManifestAsync(SkillListItem skill, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadManifest(skill, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<SkillFileEntry>> ListFilesAsync(SkillListItem skill, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SkillFileEntry>>(() => ListFiles(skill, cancellationToken), cancellationToken);

    public Task<string> ReadTextFileAsync(SkillListItem skill, string relativePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadTextFile(skill, relativePath, cancellationToken), cancellationToken);

    public Task<string> ResolveExternalResourcePathAsync(SkillListItem skill, string relativePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => ResolveExternalResourcePath(skill, relativePath, cancellationToken), cancellationToken);

    public Task<SkillListItem> SaveManifestAsync(SkillListItem skill, string content, string expectedHash, CancellationToken cancellationToken = default) =>
        Task.Run(() => SaveManifest(skill, content, expectedHash, cancellationToken), cancellationToken);

    public Task<SkillListItem> CreateAsync(string name, string description, CancellationToken cancellationToken = default) =>
        Task.Run(() => Create(name, description, cancellationToken), cancellationToken);

    public Task<SkillListItem> ImportAsync(string sourceDirectory, CancellationToken cancellationToken = default) =>
        Task.Run(() => Import(sourceDirectory, cancellationToken), cancellationToken);

    public Task ExportAsync(SkillListItem skill, string destinationRoot, CancellationToken cancellationToken = default) =>
        Task.Run(() => Export(skill, destinationRoot, cancellationToken), cancellationToken);

    public Task DeleteAsync(SkillListItem skill, CancellationToken cancellationToken = default) =>
        Task.Run(() => Delete(skill, cancellationToken), cancellationToken);

    private IReadOnlyList<SkillListItem> List(
        string? codexConfig,
        AntigravitySkillConfigSnapshot? antigravityConfig,
        DshSkillRootSnapshot? dshSnapshot,
        CancellationToken cancellationToken)
    {
        var root = SkillRootPath;
        if (!Directory.Exists(root))
        {
            if (_customRoot is not null) throw new DirectoryNotFoundException($"自定义技能库不可用：{root}");
            return Array.Empty<SkillListItem>();
        }
        EnsureUserRootChainSafe(root);
        EnsureNotReparsePoint(root);
        var entries = new List<SkillListItem>();
        foreach (var directory in Directory.EnumerateDirectories(root).Take(MaximumSkillDirectories + 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            if (name.StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (entries.Count == MaximumSkillDirectories) break;
            if (IsReparsePoint(directory))
            {
                var skipped = new HarnessSkillEnablement(HarnessSkillEnablementStatus.Unconfigured, null, false);
                entries.Add(new(name, directory, null, null, null, "技能文件夹是链接或快捷方式，已跳过。", string.Empty, false, false,
                    CodexSkillEnablementStatus.Unconfigured, null, skipped, skipped));
                continue;
            }
            entries.Add(ReadSkillItem(directory, codexConfig, antigravityConfig, dshSnapshot));
        }
        return entries.OrderBy(static item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static item => item.DirectoryName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private SkillListItem ReadSkillItem(
        string directory,
        string? codexConfig,
        AntigravitySkillConfigSnapshot? antigravityConfig,
        DshSkillRootSnapshot? dshSnapshot)
    {
        var directoryName = Path.GetFileName(directory);
        var manifest = Path.Combine(directory, "SKILL.md");
        string? text = null;
        var hash = string.Empty;
        var hasBom = false;
        string? error = null;
        if (!File.Exists(manifest)) error = "缺少必需文件 SKILL.md。";
        else if (IsReparsePoint(manifest)) error = "SKILL.md 是链接或快捷方式，已跳过。";
        else
        {
            try
            {
                if (new FileInfo(manifest).Length > SkillManifestParser.MaximumManifestBytes)
                    error = "SKILL.md 超过 256 KiB 上限，无法读取。";
                else
                {
                    var bytes = ReadBounded(manifest, SkillManifestParser.MaximumManifestBytes);
                    hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
                    text = StrictUtf8.GetString(hasBom ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes);
                    hash = Convert.ToHexString(SHA256.HashData(bytes));
                }
            }
            catch (DecoderFallbackException) { error = "SKILL.md 不是有效的 UTF-8 文件。"; }
            catch (Exception exception) when (IsPathOrAccessException(exception)) { error = "无法读取 SKILL.md：" + exception.Message; }
        }

        var parsed = text is null ? null : SkillManifestParser.Parse(directoryName, text);
        string? version = null;
        if (text is not null)
        {
            var (frontMatter, _, _) = SkillManifestParser.ExtractFrontMatterAndBody(text);
            if (frontMatter is not null)
                version = SkillManifestParser.ReadOptionalDisplayValue(frontMatter, "version");
        }
        if (error is null && parsed is { IsValid: false }) error = parsed.Error;
        var metadataPath = Path.Combine(directory, "agents", "openai.yaml");
        var displayName = (null as string);
        var shortDescription = (null as string);
        if (File.Exists(metadataPath) && !IsReparsePoint(Path.Combine(directory, "agents")) && !IsReparsePoint(metadataPath))
        {
            try
            {
                if (new FileInfo(metadataPath).Length <= 64 * 1024)
                {
                    var metadata = ReadBounded(metadataPath, 64 * 1024);
                    var metadataText = StrictUtf8.GetString(metadata.AsSpan().StartsWith(Encoding.UTF8.Preamble)
                        ? metadata.AsSpan(Encoding.UTF8.Preamble.Length) : metadata);
                    (displayName, shortDescription) = SkillManifestParser.ReadUiMetadata(metadataText);
                }
            }
            catch (Exception exception) when (IsPathOrAccessException(exception) || exception is DecoderFallbackException) { }
        }

        var status = CodexSkillConfigEditor.Inspect(codexConfig, directory);
        var isValid = parsed?.Name is not null && error is null;
        var antigravity = antigravityConfig is null
            ? new HarnessSkillEnablement(HarnessSkillEnablementStatus.Unconfigured, true, false, "未加载 Antigravity 配置。")
            : AntigravitySkillConfigEditor.Inspect(
                antigravityConfig.Text,
                antigravityConfig.GeminiConfigDirectory,
                SkillRootPath,
                directory,
                directoryName,
                antigravityConfig.IsGlobalSkillsLinked,
                antigravityConfig.DirectGlobalSkillFolders.Contains(directoryName),
                antigravityConfig.CliOverrideFolders.Contains(directoryName),
                antigravityConfig.GeminiSkillsDirectory,
                antigravityConfig.UserProfileDirectory,
                antigravityConfig.OverrideLocationsBySkill is not null &&
                    antigravityConfig.OverrideLocationsBySkill.TryGetValue(directoryName, out var overrideLocations)
                    ? overrideLocations
                    : null);
        var dsh = dshSnapshot is null
            ? new HarnessSkillEnablement(HarnessSkillEnablementStatus.Unconfigured, true, false, "未加载 DSH 配置。")
            : DshSkillConfigEditor.Inspect(dshSnapshot, parsed?.Name, directoryName, isValid);

        return new(directoryName, directory, parsed?.Name, displayName, shortDescription ?? parsed?.Description, error,
            hash, hasBom, parsed?.DirectoryNameMatches ?? false, status.Status, status.Enabled, antigravity, dsh, version,
            CodexUsesUnsupportedDirectorySelector: status.UsesUnsupportedDirectorySelector);
    }

    private string ReadManifest(SkillListItem skill, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSkillDirectory(skill.DirectoryPath);
        var path = Path.Combine(skill.DirectoryPath, "SKILL.md");
        EnsureNotReparsePoint(path);
        var bytes = ReadBounded(path, SkillManifestParser.MaximumManifestBytes);
        return StrictUtf8.GetString(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)
            ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes);
    }

    private IReadOnlyList<SkillFileEntry> ListFiles(SkillListItem skill, CancellationToken cancellationToken)
    {
        EnsureSkillDirectory(skill.DirectoryPath);
        var results = new List<SkillFileEntry>();
        var pending = new Stack<(string Full, string Relative)>();
        pending.Push((skill.DirectoryPath, string.Empty));
        while (pending.Count > 0 && results.Count < MaximumResourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();
            foreach (var child in Directory.EnumerateFileSystemEntries(current.Full).OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var relative = current.Relative.Length == 0 ? Path.GetFileName(child) : Path.Combine(current.Relative, Path.GetFileName(child));
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                results.Add(new(relative, Path.GetFileName(child), isDirectory, isDirectory ? null : new FileInfo(child).Length));
                if (isDirectory && results.Count < MaximumResourceFiles) pending.Push((child, relative));
                if (results.Count >= MaximumResourceFiles) break;
            }
        }
        return results.OrderBy(static entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private string ReadTextFile(SkillListItem skill, string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSkillDirectory(skill.DirectoryPath);
        var fullPath = ResolveRelativePath(skill.DirectoryPath, relativePath);
        EnsureNoReparsePoints(skill.DirectoryPath, fullPath);
        var bytes = ReadBounded(fullPath, MaximumResourcePreviewBytes);
        try { return StrictUtf8.GetString(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes); }
        catch (DecoderFallbackException exception) { throw new InvalidDataException("文件不是有效的 UTF-8 文本。", exception); }
    }

    private string ResolveExternalResourcePath(SkillListItem skill, string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSkillDirectory(skill.DirectoryPath);
        var fullPath = ResolveRelativePath(skill.DirectoryPath, relativePath);
        EnsureNoReparsePoints(skill.DirectoryPath, fullPath);
        if ((File.GetAttributes(fullPath) & FileAttributes.Directory) != 0)
            throw new UnauthorizedAccessException("只能打开文件，不能直接打开文件夹。");
        return fullPath;
    }

    private SkillListItem SaveManifest(SkillListItem skill, string content, string expectedHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSkillDirectory(skill.DirectoryPath);
        var parsed = SkillManifestParser.Parse(skill.DirectoryName, content);
        if (!parsed.IsValid) throw new InvalidDataException(parsed.Error);
        var path = Path.Combine(skill.DirectoryPath, "SKILL.md");
        EnsureNotReparsePoint(path);
        var currentBytes = ReadBounded(path, SkillManifestParser.MaximumManifestBytes);
        var currentHash = Convert.ToHexString(SHA256.HashData(currentBytes));
        if (!string.Equals(currentHash, expectedHash, StringComparison.Ordinal))
            throw new IOException("SKILL.md 已被其他程序修改。请重新加载后再保存（当前编辑内容已保留）。");
        var hasBom = currentBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var textBytes = StrictUtf8.GetBytes(content);
        var bytes = textBytes;
        if (hasBom)
        {
            bytes = new byte[Encoding.UTF8.Preamble.Length + textBytes.Length];
            Encoding.UTF8.Preamble.CopyTo(bytes);
            textBytes.CopyTo(bytes, Encoding.UTF8.Preamble.Length);
        }
        AtomicWrite(path, bytes, expectedHash);
        var updated = ReadSkillItem(skill.DirectoryPath, null, null, null);
        if (!updated.IsValid) throw new InvalidDataException(updated.Error);
        return updated;
    }

    private SkillListItem Create(string name, string description, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var safeName = name.Trim();
        var escapedDescription = description.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var parsed = SkillManifestParser.Parse(safeName, $"---\nname: {safeName}\ndescription: {System.Text.Json.JsonSerializer.Serialize(escapedDescription)}\n---\n\n");
        if (!parsed.IsValid) throw new InvalidDataException(parsed.Error);
        var root = EnsureWritableRoot();
        var target = Path.Combine(root, safeName);
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("同名技能文件夹已存在，请更换名称。");
        Directory.CreateDirectory(target);
        var content = $"---{Environment.NewLine}name: {safeName}{Environment.NewLine}description: {System.Text.Json.JsonSerializer.Serialize(escapedDescription)}{Environment.NewLine}---{Environment.NewLine}{Environment.NewLine}";
        using (var stream = new FileStream(Path.Combine(target, "SKILL.md"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(content);
        }
        return ReadSkillItem(target, null, null, null);
    }

    private SkillListItem Import(string sourceDirectory, CancellationToken cancellationToken)
    {
        var source = Path.GetFullPath(sourceDirectory);
        EnsureNotReparsePoint(source);
        var sourceItem = ReadSkillItem(source, null, null, null);
        if (!sourceItem.IsValid) throw new InvalidDataException(sourceItem.Error ?? "所选文件夹不是有效的技能目录。");
        var root = EnsureWritableRoot();
        var target = Path.Combine(root, sourceItem.Name!);
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException($"同名技能已存在：{sourceItem.Name}");
        var staging = Path.Combine(root, StagingPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            long totalBytes = 0;
            var count = 0;
            CopyTree(source, staging, ref count, ref totalBytes, cancellationToken);
            var staged = ReadSkillItem(staging, null, null, null);
            if (!staged.IsValid) throw new InvalidDataException(staged.Error ?? "导入的技能格式无效。");
            Directory.Move(staging, target);
            return ReadSkillItem(target, null, null, null);
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    private void Export(SkillListItem skill, string destinationRoot, CancellationToken cancellationToken)
    {
        EnsureSkillDirectory(skill.DirectoryPath);
        var exportRoot = Path.GetFullPath(destinationRoot);
        if (IsSameOrDescendant(skill.DirectoryPath, exportRoot))
            throw new IOException("不能把技能导出到它自己的文件夹里面。");
        var destination = Path.Combine(exportRoot, skill.DirectoryName);
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("目标文件夹中已存在同名技能，未覆盖。");
        var parent = Path.GetDirectoryName(destination) ?? throw new InvalidOperationException("导出路径无效。");
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, ".llmgateway-export-" + Guid.NewGuid().ToString("N"));
        long totalBytes = 0;
        var count = 0;
        try
        {
            CopyTree(skill.DirectoryPath, staging, ref count, ref totalBytes, cancellationToken);
            Directory.Move(staging, destination);
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    private static bool IsSameOrDescendant(string root, string candidate)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var relative = Path.GetRelativePath(normalizedRoot, normalizedCandidate);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private void Delete(SkillListItem skill, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSkillDirectory(skill.DirectoryPath);
        FileSystem.DeleteDirectory(skill.DirectoryPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
    }

    private string EnsureWritableRoot()
    {
        var root = SkillRootPath;
        if (_customRoot is not null)
        {
            SkillLibraryPath.CheckPhysicalChain(root);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"自定义技能库不可用：{root}");
            return root;
        }
        var profile = Path.GetDirectoryName(Path.GetDirectoryName(root)!)!;
        if (!Directory.Exists(profile)) throw new DirectoryNotFoundException("找不到 Windows 用户目录。");
        var agents = Path.Combine(profile, ".agents");
        EnsureNotReparsePoint(profile);
        if (Directory.Exists(agents)) EnsureNotReparsePoint(agents);
        else Directory.CreateDirectory(agents);
        if (Directory.Exists(root)) EnsureNotReparsePoint(root);
        else Directory.CreateDirectory(root);
        return root;
    }

    private void EnsureSkillDirectory(string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(SkillRootPath);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("只能管理技能根目录下的技能文件夹。");
        EnsureUserRootChainSafe(root);
        EnsureNotReparsePoint(root);
        EnsureNotReparsePoint(full);
    }

    private void EnsureUserRootChainSafe(string root)
    {
        if (_customRoot is not null)
        {
            SkillLibraryPath.CheckPhysicalChain(root);
            return;
        }
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var agents = Path.GetDirectoryName(fullRoot) ?? throw new InvalidOperationException("技能根目录无效。");
        var profile = Path.GetDirectoryName(agents) ?? throw new InvalidOperationException("用户目录无效。");
        EnsureNotReparsePoint(profile);
        EnsureNotReparsePoint(agents);
        EnsureNotReparsePoint(fullRoot);
    }

    private static void EnsureNoReparsePoints(string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            EnsureNotReparsePoint(current);
        }
    }

    private static string ResolveRelativePath(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new UnauthorizedAccessException("请提供技能文件夹内的相对路径。");
        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        var relative = Path.GetRelativePath(root, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new UnauthorizedAccessException("文件路径超出了技能文件夹范围。");
        return full;
    }

    private static void CopyTree(string source, string destination, ref int count, ref long totalBytes, CancellationToken cancellationToken)
    {
        if (IsReparsePoint(source)) throw new UnauthorizedAccessException("不支持导入或复制链接文件夹。");
        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > MaximumResourceFiles) throw new InvalidDataException("技能文件数量超过 2,000 个上限。");
            if (IsReparsePoint(entry)) throw new UnauthorizedAccessException("导入的文件夹包含链接或快捷方式，已取消导入。");
            var target = Path.Combine(destination, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyTree(entry, target, ref count, ref totalBytes, cancellationToken);
            else CopyBoundedFile(entry, target, ref totalBytes, cancellationToken);
        }
    }

    private static byte[] ReadBounded(string path, long maximumBytes)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32 * 1024, FileOptions.SequentialScan);
        if (input.Length > maximumBytes) throw new InvalidDataException($"文件超过 {maximumBytes:N0} 字节上限，无法读取。");
        using var output = new MemoryStream((int)Math.Min(input.Length, maximumBytes));
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (output.Length + read > maximumBytes) throw new InvalidDataException($"文件超过 {maximumBytes:N0} 字节上限，无法读取。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void CopyBoundedFile(string source, string destination, ref long totalBytes, CancellationToken cancellationToken)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        if (input.Length > MaximumImportedSkillBytes - totalBytes)
            throw new InvalidDataException("技能总大小超过 256 MiB 上限。");
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (read > MaximumImportedSkillBytes - totalBytes)
                throw new InvalidDataException("技能总大小超过 256 MiB 上限。");
            output.Write(buffer, 0, read);
            totalBytes += read;
        }
    }

    private static void AtomicWrite(string path, byte[] bytes, string expectedHash)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!File.Exists(path) || !string.Equals(Convert.ToHexString(SHA256.HashData(ReadBounded(path, SkillManifestParser.MaximumManifestBytes))), expectedHash, StringComparison.Ordinal))
                throw new IOException("SKILL.md 已被其他程序修改。请重新加载后再保存（当前编辑内容已保留）。");
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (IsReparsePoint(path)) throw new UnauthorizedAccessException("不支持读取链接或快捷方式。");
    }

    private static bool IsPathOrAccessException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;
}
