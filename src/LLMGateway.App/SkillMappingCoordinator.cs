using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;

namespace LLMGateway.App;

internal sealed record SkillLibraryMappingRequest(SkillHarnessKind Harness, string Source);
internal sealed record SkillLibraryStubMove(string Source, string Backup, string Identity, string ManifestHash);
internal sealed record SkillLibraryPlan(string Root, string LegacyRoot, string Revision, SkillLibraryMove[] Moves,
    SkillLibraryMappingRequest[] Mappings, string[] LegacySnapshots, string RootIdentity, SkillLibraryStubMove[] Stubs);
internal sealed record SkillLibraryTransaction(SkillLibraryPlan Plan, bool RollingBack);
internal sealed record PendingSkillMapping(SkillMappingEntry Entry, bool Removing);
internal sealed record SkillLibraryState(int Version, string? Root, SkillMappingEntry[] Mappings,
    SkillLibraryTransaction? Transaction = null, PendingSkillMapping? Pending = null);
internal sealed record SkillLibrarySnapshot(SkillLibraryState State, Utf8ConfigFileSnapshot File)
{
    public string Revision => File.Hash;
}

internal sealed class SkillLibrarySettingsStore(IDataDirectoryProvider directories)
{
    private const string Name = "skills-mappings.json";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private string FilePath => directories.GetFilePath(Name);
    public string DataRoot => directories.DirectoryPath;
    public SemaphoreSlim Gate => Utf8ConfigFileIo.GetLock(FilePath);

    public SkillLibrarySnapshot Read()
    {
        SkillLibraryPath.CheckPhysicalChain(FilePath);
        var file = Utf8ConfigFileIo.Read(FilePath, Name);
        if (file.Text is null) return new(new(1, null, []), file);
        var state = JsonSerializer.Deserialize<SkillLibraryState>(file.Text, Options);
        if (state is not { Version: 1, Mappings: not null } ||
            (state.Transaction is null && (state.Root is not null || state.Mappings.Length > 0 || state.Pending is not null)) ||
            (state.Transaction is { Plan: not { Moves: not null, Stubs: not null, Mappings: not null, LegacySnapshots: not null, RootIdentity.Length: > 0 } }) ||
            (state.Root is not null && !SkillLibraryPath.Same(state.Root, state.Transaction?.Plan.Root)))
            throw new InvalidDataException("技能库状态文件格式不受支持，未修改技能或 Harness 入口。");
        return new(state, file);
    }

    public SkillLibrarySnapshot Save(SkillLibrarySnapshot snapshot, SkillLibraryState state)
    {
        SkillLibraryPath.CheckPhysicalChain(FilePath);
        var text = JsonSerializer.Serialize(state, Options);
        if (System.Text.Encoding.UTF8.GetByteCount(text) > Utf8ConfigFileIo.MaximumConfigBytes)
            throw new InvalidDataException("技能库映射记录超过大小上限。");
        Utf8ConfigFileIo.AtomicWrite(snapshot.File, text, Name, Name);
        return Read();
    }
}

internal static class SkillLibraryPath
{
    public static string Normalize(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("请选择绝对目录路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static void CheckPhysicalChain(string path)
    {
        for (string? current = Normalize(path); current is not null; current = Path.GetDirectoryName(current))
            Utf8ConfigFileIo.EnsureNotReparsePoint(current, $"路径包含链接，无法安全操作：{current}");
    }
}

internal sealed class SkillMappingCoordinator
{
    private readonly SkillLibrarySettingsStore _settings;
    private readonly LocalSkillStore _legacy;
    private readonly ISkillHarnessMappingAdapter[] _adapters;
    private readonly string[] _excludedRoots;
    private readonly CodexSkillConfigFileStore _codex;
    private readonly AntigravitySkillConfigFileStore _antigravity;
    private readonly DshSkillConfigFileStore _dsh;

    public SkillMappingCoordinator(SkillLibrarySettingsStore settings, LocalSkillStore legacy,
        CodexSkillConfigFileStore codex, AntigravitySkillConfigFileStore antigravity, DshSkillConfigFileStore dsh,
        ISkillHarnessMappingAdapter[]? adapters = null, string[]? excludedRoots = null)
    {
        _settings = settings;
        _legacy = legacy;
        _codex = codex;
        _antigravity = antigravity;
        _dsh = dsh;
        _adapters = adapters ??
        [
            new JunctionSkillMappingAdapter(SkillHarnessKind.Codex, Path.Combine(Path.GetDirectoryName(codex.ConfigPath)!, "skills")),
            new AntigravitySkillMappingAdapter(antigravity.ManifestPath),
            new JunctionSkillMappingAdapter(SkillHarnessKind.Dsh, dsh.DshSkillsPath),
        ];
        _excludedRoots = excludedRoots ??
        [
            legacy.SkillRootPath, _settings.DataRoot, .. _adapters.Select(adapter => adapter.Root),
            antigravity.GeminiSkillsDirectory,
            Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(legacy.SkillRootPath)!)!, ".gemini", "skills"),
        ];
    }

    public SkillLibrarySnapshot Read() => _settings.Read();

    public Task<IReadOnlyList<SkillListItem>> ReadCatalogAsync(SkillLibrarySnapshot snapshot, LocalSkillStore library) => LockedAsync<IReadOnlyList<SkillListItem>>(async () =>
    {
        RequireRevision(snapshot.Revision);
        var root = snapshot.State.Root ?? throw new InvalidOperationException("自定义技能库未启用。");
        RequireLibrary(root, snapshot.State.Transaction?.Plan.RootIdentity);
        if (!SkillLibraryPath.Same(library.SkillRootPath, root)) throw new IOException("技能库路径快照已改变。");
        var items = await library.ListAsync(null);
        var legacyRoot = _legacy.SkillRootPath;
        var codex = await TryReadAsync(() => _codex.ReadAsync());
        var antigravity = await TryReadAsync(() => _antigravity.ReadAsync(legacyRoot));
        var dsh = await TryReadAsync(() => _dsh.ReadAsync(legacyRoot));
        return items.Select(item => Describe(snapshot, item, codex, antigravity, dsh)).ToArray();
    });

    public Task<SkillLibraryPlan> PreviewAsync(string directory) => LockedAsync(() => BuildPlanAsync(directory, Read()));

    public Task ApplyAsync(SkillLibraryPlan plan) => LockedAsync(async () =>
    {
        var snapshot = RequireRevision(plan.Revision);
        var current = await BuildPlanAsync(plan.Root, snapshot);
        if (plan.RootIdentity != current.RootIdentity || !plan.LegacySnapshots.SequenceEqual(current.LegacySnapshots) ||
            !plan.Mappings.SequenceEqual(current.Mappings) || !plan.Moves.Select(Summary).SequenceEqual(current.Moves.Select(Summary)) ||
            !plan.Stubs.Select(StubSummary).SequenceEqual(current.Stubs.Select(StubSummary)))
            throw new IOException("源文件或 Harness 状态在预览后发生变化，请重新预览。");
        snapshot = Save(snapshot, snapshot.State with { Transaction = new(plan, false) });
        Resume(snapshot);
    });

    public Task ResumeAsync(string? revision = null) => LockedAsync(() =>
    {
        Resume(revision is null ? Read() : RequireRevision(revision));
        return Task.CompletedTask;
    });

    public Task RollbackAsync(string revision) => LockedAsync(() =>
    {
        var snapshot = RequireRevision(revision);
        if (snapshot.State.Transaction is { } transaction)
        {
            RequireLibrary(transaction.Plan.Root, transaction.Plan.RootIdentity);
            foreach (var move in transaction.Plan.Moves) SkillLibraryMigration.ValidateRollback(move, transaction.Plan.LegacyRoot, transaction.Plan.Root);
            snapshot = Save(snapshot, snapshot.State with { Transaction = transaction with { RollingBack = true } });
        }
        else if (snapshot.State.Root is not null)
        {
            // A completed migration retains its plan so that the original legacy files can be restored.
            throw new InvalidOperationException("缺少恢复计划，无法安全回退。");
        }
        Resume(snapshot);
        return Task.CompletedTask;
    });

    public Task SetEnabledAsync(string revision, SkillListItem item, SkillHarnessKind harness, bool enabled) => LockedAsync(() =>
    {
        var snapshot = RequireRevision(revision);
        ValidateAction(snapshot, item);
        ChangeMapping(snapshot, item.DirectoryPath, harness, enabled);
        return Task.CompletedTask;
    });

    public Task DeleteAsync(string revision, LocalSkillStore library, SkillListItem item) => LockedAsync(async () =>
    {
        var snapshot = RequireRevision(revision);
        ValidateAction(snapshot, item);
        var entries = snapshot.State.Mappings.Where(entry => SkillLibraryPath.Same(item.DirectoryPath, entry.Source)).ToArray();
        foreach (var entry in entries)
            if (ResolveAdapter(entry.Harness).Inspect(entry.Source, entry).Enabled != true)
                throw new IOException("技能的现有映射无法安全解除，请先处理入口冲突。");
        foreach (var entry in entries)
            snapshot = ChangeMapping(snapshot, entry.Source, entry.Harness, false);
        await library.DeleteAsync(item);
    });

    public Task<T> EditFilesAsync<T>(string revision, Func<Task<T>> edit) => LockedAsync(() =>
    {
        var snapshot = RequireRevision(revision);
        if (snapshot.State.Pending is not null || IsInProgress(snapshot.State)) throw new IOException("请先恢复未完成的技能库操作。");
        if (snapshot.State.Root is { } root) RequireLibrary(root, snapshot.State.Transaction?.Plan.RootIdentity);
        return edit();
    });

    private async Task<SkillLibraryPlan> BuildPlanAsync(string directory, SkillLibrarySnapshot snapshot)
    {
        if (snapshot.State.Root is not null || snapshot.State.Transaction is not null || snapshot.State.Pending is not null)
            throw new InvalidOperationException("请先恢复或回退当前技能库，再选择其他目录。");
        var root = SkillLibraryPath.Normalize(directory);
        if (Path.GetPathRoot(root) == root || root.StartsWith("\\\\", StringComparison.Ordinal) ||
            _excludedRoots.Any(other => SkillLibraryPath.Contains(other, root) || SkillLibraryPath.Contains(root, other)))
            throw new IOException("请选择本机磁盘上与旧共享目录及 Harness 私有目录分开的技能库目录。");
        RequireLibrary(root);
        var rootIdentity = SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(root);
        var legacyRoot = _legacy.SkillRootPath;
        var moves = SkillLibraryMigration.Preview(legacyRoot, root);
        if (moves.Length == 0) return new(root, legacyRoot, snapshot.Revision, moves, [], [], rootIdentity, []);
        var codex = await _codex.ReadAsync();
        var antigravity = await _antigravity.ReadAsync(legacyRoot);
        var dsh = await _dsh.ReadAsync(legacyRoot);
        var legacyItems = await _legacy.ListAsync(codex.Text, antigravity, dsh);
        var mappings = new List<SkillLibraryMappingRequest>();
        var stubs = new List<SkillLibraryStubMove>();
        var archiveName = ".llmgateway-skill-stub-backup-" + Guid.NewGuid().ToString("N");
        foreach (var move in moves)
        {
            var item = legacyItems.SingleOrDefault(item => SkillLibraryPath.Same(item.DirectoryPath, move.LegacyPath));
            if (item is not { IsValid: true, DirectoryNameMatches: true })
                throw new IOException($"请先修复旧技能的清单或目录名：{move.Name}");
            foreach (var adapter in _adapters)
            {
                var legacy = GetStatus(item, adapter.Harness);
                if (legacy.Enabled is null || legacy.Status is HarnessSkillEnablementStatus.Shadowed or HarnessSkillEnablementStatus.Conflict or HarnessSkillEnablementStatus.InvalidConfiguration)
                    throw new IOException($"无法安全迁移 {move.Name} 的 {adapter.Harness} 状态：{legacy.Message}");
                if (legacy.Enabled != true)
                {
                    if (adapter.Harness == SkillHarnessKind.Dsh)
                    {
                        var oldStub = dsh.Entries.Single(entry => entry.SkillName == item.Name && entry.IsManagedStub && entry.IsCleanStubDirectory);
                        stubs.Add(PreviewStub(dsh.DshSkillsPath, archiveName, item, oldStub));
                    }
                    continue;
                }
                var target = adapter.Inspect(move.LibraryPath, null);
                if (target.Status != HarnessSkillEnablementStatus.Unconfigured && (!target.CanToggle || target.Enabled != false))
                    throw new IOException($"{move.Name} 的 {adapter.Harness} 入口不能迁移：{target.Message}");
                mappings.Add(new(adapter.Harness, move.LibraryPath));
            }
        }
        return new(root, legacyRoot, snapshot.Revision, moves, mappings.ToArray(), [codex.Hash, antigravity.Hash, dsh.Hash], rootIdentity, stubs.ToArray());
    }

    private static (string, string, string, string) Summary(SkillLibraryMove move) => (move.LegacyPath, move.LibraryPath, move.Fingerprint, move.OriginalIdentity);

    private static (string, string, string) StubSummary(SkillLibraryStubMove stub) => (stub.Source, stub.Identity, stub.ManifestHash);

    private static SkillLibraryStubMove PreviewStub(string skills, string archiveName, SkillListItem item, DshSkillDirectoryEntry entry)
    {
        var source = Path.Combine(skills, item.DirectoryName);
        if (!SkillLibraryPath.Same(source, entry.FullPath)) throw new IOException($"DSH 旧占位位置不匹配：{entry.FullPath}");
        SkillLibraryPath.CheckPhysicalChain(source);
        var manifest = Utf8ConfigFileIo.Read(Path.Combine(source, "SKILL.md"), "DSH SKILL.md");
        var expected = DshSkillConfigEditor.BuildDisableStubManifest(item.Name!, item.DirectoryPath);
        if (manifest.Text != expected || manifest.Encoding.GetPreamble().Length != 0)
            throw new IOException($"DSH 旧占位内容被修改，无法迁移：{source}");
        var backup = Path.Combine(Path.GetDirectoryName(skills)!, archiveName, item.DirectoryName);
        var move = new SkillLibraryStubMove(source, backup, SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(source), manifest.Hash);
        CheckStub(move, source);
        return move;
    }

    private static void CheckStub(SkillLibraryStubMove move, string path)
    {
        SkillLibraryPath.CheckPhysicalChain(path);
        if (SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(path) != move.Identity ||
            !Directory.EnumerateFileSystemEntries(path).Take(2).SequenceEqual([Path.Combine(path, "SKILL.md")], StringComparer.OrdinalIgnoreCase) ||
            Utf8ConfigFileIo.Read(Path.Combine(path, "SKILL.md"), "DSH SKILL.md").Hash != move.ManifestHash)
            throw new IOException($"DSH 旧占位文件发生变化，未移动：{path}");
    }

    private void MoveStub(SkillLibraryStubMove move, bool reverse)
    {
        var root = ResolveAdapter(SkillHarnessKind.Dsh).Root;
        var name = Path.GetFileName(move.Source);
        var archive = Path.GetDirectoryName(move.Backup);
        if (!SkillLibraryPath.Same(Path.GetDirectoryName(move.Source), root) || archive is null ||
            !SkillLibraryPath.Same(Path.GetDirectoryName(archive), Path.GetDirectoryName(root)) ||
            !Path.GetFileName(archive).StartsWith(".llmgateway-skill-stub-backup-", StringComparison.Ordinal) ||
            !SkillLibraryPath.Same(Path.GetFileName(move.Backup), name))
            throw new IOException("DSH 旧占位的恢复路径不在已验证目录内。");
        var from = reverse ? move.Backup : move.Source;
        var to = reverse ? move.Source : move.Backup;
        SkillLibraryPath.CheckPhysicalChain(from);
        SkillLibraryPath.CheckPhysicalChain(to);
        if (SkillMappingNativeFileSystem.TryGetAttributes(to) is not null)
        {
            if (SkillMappingNativeFileSystem.TryGetAttributes(from) is not null)
                throw new IOException($"DSH 旧占位回退位置已被占用：{to}");
            CheckStub(move, to);
            return;
        }
        CheckStub(move, from);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        SkillLibraryPath.CheckPhysicalChain(Path.GetDirectoryName(to)!);
        Directory.Move(from, to);
        CheckStub(move, to);
    }

    private static HarnessSkillEnablement GetStatus(SkillListItem item, SkillHarnessKind harness) => harness switch
    {
        SkillHarnessKind.Codex => item.Codex,
        SkillHarnessKind.Antigravity => item.Antigravity,
        SkillHarnessKind.Dsh => item.Dsh,
        _ => throw new ArgumentOutOfRangeException(nameof(harness)),
    };

    private SkillListItem Describe(SkillLibrarySnapshot snapshot, SkillListItem item,
        CodexSkillConfigSnapshot? codexSnapshot, AntigravitySkillConfigSnapshot? antigravity, DshSkillRootSnapshot? dsh)
    {
        HarnessSkillEnablement Inspect(SkillHarnessKind harness)
        {
            if (!item.IsValid || !item.DirectoryNameMatches)
                return new(HarnessSkillEnablementStatus.InvalidConfiguration, null, false, "技能清单或目录名无效。");
            if (snapshot.State.Pending is not null || IsInProgress(snapshot.State))
                return new(HarnessSkillEnablementStatus.Conflict, null, false, "有未完成的技能库操作，请先恢复或回退。");
            try
            {
                var status = ResolveAdapter(harness).Inspect(item.DirectoryPath, Find(snapshot.State, item.DirectoryPath, harness));
                var scopeNote = harness switch
                {
                    SkillHarnessKind.Codex => "Codex 自定义库开关只控制当前技能入口；其他路径、项目或用户根中的同名技能仍可能加载。",
                    SkillHarnessKind.Dsh => "作用范围：DSH 用户级自定义技能入口。工作区 .dsh/skills、.agents/skills 或其他自定义目录中的同名技能仍可能被发现。",
                    _ => null,
                };
                if (scopeNote is not null)
                    status = status with { Message = string.IsNullOrWhiteSpace(status.Message) ? scopeNote : $"{status.Message} {scopeNote}" };
                if (status.Status is HarnessSkillEnablementStatus.Conflict or HarnessSkillEnablementStatus.InvalidConfiguration) return status;
                var sharedSource = Path.Combine(_legacy.SkillRootPath, item.DirectoryName, "SKILL.md");
                string? external = harness switch
                {
                    SkillHarnessKind.Codex when status.Enabled == true && codexSnapshot is not null &&
                        CodexSkillConfigEditor.Inspect(codexSnapshot.Text, item.DirectoryPath).Enabled == false => "Codex 配置中有针对本体路径的禁用规则。",
                    SkillHarnessKind.Codex or SkillHarnessKind.Dsh when File.Exists(sharedSource) => $"仍有旧共享来源：{sharedSource}",
                    SkillHarnessKind.Antigravity when antigravity?.CliOverrideFolders.Contains(item.DirectoryName) == true =>
                        antigravity.OverrideLocationsBySkill is not null &&
                        antigravity.OverrideLocationsBySkill.TryGetValue(item.DirectoryName, out var locs) &&
                        locs.Count > 0
                            ? $"Antigravity 独立技能目录存在同名来源：{string.Join("、", locs)}。"
                            : "Antigravity CLI 存在同名技能来源。",
                    SkillHarnessKind.Antigravity when antigravity?.DirectGlobalSkillFolders.Contains(item.DirectoryName) == true ||
                                                     antigravity?.IsGlobalSkillsLinked == true && File.Exists(sharedSource) => "Antigravity 私有技能目录存在可独立发现的同名来源。",
                    SkillHarnessKind.Dsh when !string.IsNullOrEmpty(dsh?.AgentsHomeMismatch) => $"DSH_AGENTS_HOME 指向其他共享来源：{dsh.AgentsHomeMismatch}",
                    SkillHarnessKind.Dsh when dsh?.Entries.Any(entry => entry.SkillName == item.Name && !SkillLibraryPath.Same(entry.EntryName, item.DirectoryName)) == true => "DSH 私有目录存在其他同名技能。",
                    _ => null,
                };
                return external is null ? status : status with { Status = HarnessSkillEnablementStatus.Shadowed, Message = $"{status.Message} {external}" };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
            {
                return new(HarnessSkillEnablementStatus.InvalidConfiguration, null, false, exception.Message);
            }
        }
        if (!item.IsValid || !item.DirectoryNameMatches)
            return item with { LibraryRevision = snapshot.Revision, MappedCodex = Inspect(SkillHarnessKind.Codex), CodexEnabled = null,
                Antigravity = Inspect(SkillHarnessKind.Antigravity), Dsh = Inspect(SkillHarnessKind.Dsh) };
        if (!SkillDirectoryIdentity.TryGetPhysicalDirectoryIdentity(item.DirectoryPath, out var identity))
            throw new IOException($"技能目录在扫描期间发生变化：{item.DirectoryName}");
        var codex = Inspect(SkillHarnessKind.Codex);
        return item with
        {
            MappedCodex = codex, CodexEnabled = codex.Enabled,
            Antigravity = Inspect(SkillHarnessKind.Antigravity), Dsh = Inspect(SkillHarnessKind.Dsh),
            LibraryRevision = snapshot.Revision, DirectoryIdentity = identity,
        };
    }

    private static async Task<T?> TryReadAsync<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return null; }
    }

    private SkillLibrarySnapshot ChangeMapping(SkillLibrarySnapshot snapshot, string source, SkillHarnessKind harness, bool enabled)
    {
        var owned = Find(snapshot.State, source, harness);
        var adapter = ResolveAdapter(harness);
        var actual = adapter.Inspect(source, owned);
        if (!actual.CanToggle || actual.Enabled is null) throw new IOException(actual.Message ?? "Harness 入口存在冲突。");
        if (actual.Enabled == enabled) return snapshot;
        var entry = enabled ? adapter.Prepare(source) : owned ?? throw new IOException("未找到网关拥有的入口。");
        snapshot = Save(snapshot, snapshot.State with { Pending = new(entry, !enabled) });
        return CompletePending(snapshot, cancelAdd: false);
    }

    private SkillLibrarySnapshot CompletePending(SkillLibrarySnapshot snapshot, bool cancelAdd)
    {
        if (snapshot.State.Pending is not { } pending) return snapshot;
        var adapter = ResolveAdapter(pending.Entry.Harness);
        var mappings = snapshot.State.Mappings.Where(entry => entry != pending.Entry).ToList();
        if (pending.Removing) adapter.Remove(pending.Entry);
        else if (cancelAdd) adapter.CancelAdd(pending.Entry);
        else
        {
            adapter.Add(pending.Entry);
            mappings.Add(pending.Entry);
        }
        return Save(snapshot, snapshot.State with { Pending = null, Mappings = mappings.ToArray() });
    }

    private void Resume(SkillLibrarySnapshot snapshot)
    {
        var transaction = snapshot.State.Transaction;
        if (transaction is { RollingBack: true })
        {
            RequireLibrary(transaction.Plan.Root, transaction.Plan.RootIdentity);
            foreach (var move in transaction.Plan.Moves) SkillLibraryMigration.ValidateRollback(move, transaction.Plan.LegacyRoot, transaction.Plan.Root);
            snapshot = CompletePending(snapshot, cancelAdd: true);
            foreach (var entry in snapshot.State.Mappings)
                snapshot = ChangeMapping(snapshot, entry.Source, entry.Harness, false);
            foreach (var move in transaction.Plan.Moves.Reverse()) SkillLibraryMigration.Rollback(move, transaction.Plan.LegacyRoot, transaction.Plan.Root);
            foreach (var stub in transaction.Plan.Stubs.Reverse()) MoveStub(stub, reverse: true);
            Save(snapshot, snapshot.State with { Root = null, Transaction = null });
        }
        else if (transaction is not null && snapshot.State.Root is null)
        {
            RequireLibrary(transaction.Plan.Root, transaction.Plan.RootIdentity);
            snapshot = CompletePending(snapshot, cancelAdd: false);
            foreach (var move in transaction.Plan.Moves) SkillLibraryMigration.ValidateApply(move, transaction.Plan.LegacyRoot, transaction.Plan.Root);
            foreach (var move in transaction.Plan.Moves) SkillLibraryMigration.Apply(move, transaction.Plan.LegacyRoot, transaction.Plan.Root);
            foreach (var stub in transaction.Plan.Stubs) MoveStub(stub, reverse: false);
            foreach (var mapping in transaction.Plan.Mappings)
                snapshot = ChangeMapping(snapshot, mapping.Source, mapping.Harness, true);
            Save(snapshot, snapshot.State with { Root = transaction.Plan.Root });
        }
        else
        {
            if (snapshot.State.Root is { } root) RequireLibrary(root, snapshot.State.Transaction?.Plan.RootIdentity);
            CompletePending(snapshot, cancelAdd: false);
        }
    }

    public static bool IsInProgress(SkillLibraryState state) => state.Transaction is { RollingBack: true } || state.Transaction is not null && state.Root is null;

    private static SkillMappingEntry? Find(SkillLibraryState state, string source, SkillHarnessKind harness) =>
        state.Mappings.SingleOrDefault(entry => entry.Harness == harness && SkillLibraryPath.Same(entry.Source, source));

    private ISkillHarnessMappingAdapter ResolveAdapter(SkillHarnessKind harness) => _adapters.Single(adapter => adapter.Harness == harness);

    private SkillLibrarySnapshot RequireRevision(string revision)
    {
        var current = Read();
        if (current.Revision != revision) throw new IOException("技能库状态已改变，请刷新后再试。");
        return current;
    }

    private static void ValidateAction(SkillLibrarySnapshot snapshot, SkillListItem item)
    {
        var root = snapshot.State.Root ?? throw new InvalidOperationException("自定义技能库未启用。");
        if (snapshot.State.Pending is not null || IsInProgress(snapshot.State)) throw new IOException("请先恢复未完成的技能库操作。");
        RequireLibrary(root, snapshot.State.Transaction?.Plan.RootIdentity);
        var source = SkillLibraryPath.Normalize(item.DirectoryPath);
        if (!SkillLibraryPath.Same(Path.GetDirectoryName(source), root)) throw new IOException("技能不属于当前技能库。");
        var manifest = Path.Combine(source, "SKILL.md");
        SkillLibraryPath.CheckPhysicalChain(manifest);
        if (!item.IsValid || !item.DirectoryNameMatches || item.DirectoryIdentity is null ||
            !string.Equals(SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(source), item.DirectoryIdentity, StringComparison.Ordinal) ||
            !string.Equals(Utf8ConfigFileIo.Read(manifest, "SKILL.md").Hash, item.ManifestHash, StringComparison.Ordinal))
            throw new IOException("技能清单已改变或不符合映射要求，请刷新并修正后再试。");
    }

    private static void RequireLibrary(string root, string? expectedIdentity = null)
    {
        SkillLibraryPath.CheckPhysicalChain(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"自定义技能库不可用：{root}。现有设置与入口已保留。");
        if (expectedIdentity is not null && SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(root) != expectedIdentity)
            throw new IOException($"当前目录与原技能库身份不一致：{root}。请恢复原磁盘或目录。");
    }

    private SkillLibrarySnapshot Save(SkillLibrarySnapshot snapshot, SkillLibraryState state) => _settings.Save(snapshot, state);

    private Task LockedAsync(Func<Task> work) => LockedAsync(async () => { await work(); return true; });

    private Task<T> LockedAsync<T>(Func<Task<T>> work) => Task.Run(async () =>
    {
        var gate = _settings.Gate;
        await gate.WaitAsync();
        try { return await work(); }
        finally { gate.Release(); }
    });
}
