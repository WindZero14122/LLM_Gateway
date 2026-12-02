using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using Microsoft.Win32.SafeHandles;

namespace LLMGateway.App;

internal sealed record SkillMappingEntry(
    SkillHarnessKind Harness,
    string Source,
    string Target,
    string Identity,
    string? Staging = null);

internal interface ISkillHarnessMappingAdapter
{
    SkillHarnessKind Harness { get; }
    string Root { get; }
    HarnessSkillEnablement Inspect(string source, SkillMappingEntry? owned);
    SkillMappingEntry Prepare(string source);
    void Add(SkillMappingEntry entry);
    void Remove(SkillMappingEntry entry);
    void CancelAdd(SkillMappingEntry entry);
}

/// <summary>Gets a physical directory's native identity without following its final reparse point.</summary>
internal static class SkillDirectoryIdentity
{
    public static string GetPhysicalDirectoryIdentity(string path) =>
        SkillMappingNativeFileSystem.GetPhysicalDirectoryIdentity(path);

    public static bool TryGetPhysicalDirectoryIdentity(string path, out string? identity)
    {
        try
        {
            identity = GetPhysicalDirectoryIdentity(path);
            return true;
        }
        catch (Exception exception) when (SkillMappingNativeFileSystem.IsMissingPath(exception))
        {
            identity = null;
            return false;
        }
    }
}

internal sealed class JunctionSkillMappingAdapter : ISkillHarnessMappingAdapter
{
    private const string StagingDirectoryName = ".llmgateway-skill-mapping-staging";
    private readonly string _root;
    private readonly string _stagingRoot;

    public JunctionSkillMappingAdapter(SkillHarnessKind harness, string root)
    {
        if (!Enum.IsDefined(harness))
            throw new ArgumentOutOfRangeException(nameof(harness));
        if (harness == SkillHarnessKind.Antigravity)
            throw new ArgumentException("Antigravity uses a JSON mapping adapter.", nameof(harness));

        Harness = harness;
        _root = SkillMappingNativeFileSystem.NormalizePath(root);
        var parent = Path.GetDirectoryName(_root);
        if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, _root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The scan root must have a parent so staging can remain outside it.", nameof(root));

        _stagingRoot = Path.Combine(parent, StagingDirectoryName);
        if (SkillMappingNativeFileSystem.IsPathWithin(_stagingRoot, _root))
            throw new ArgumentException("The staging directory must be outside the scan root.", nameof(root));
    }

    public SkillHarnessKind Harness { get; }
    public string Root => _root;

    public HarnessSkillEnablement Inspect(string source, SkillMappingEntry? owned)
    {
        try
        {
            var fullSource = SkillMappingNativeFileSystem.NormalizePath(source);
            var target = GetTargetPath(fullSource);
            ValidateOwnedShape(owned, fullSource, target, allowNull: true);
            SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_root);

            var targetAttributes = SkillMappingNativeFileSystem.TryGetAttributes(target);
            if (targetAttributes is not null)
            {
                if ((targetAttributes.Value & FileAttributes.ReparsePoint) == 0 ||
                    (targetAttributes.Value & FileAttributes.Directory) == 0)
                {
                    return Conflict("技能目标位置已被普通文件或目录占用；网关不会覆盖它。");
                }

                if (owned is null)
                    return Conflict("技能目标位置已有未登记的链接；为保护现有内容，不会接管。");

                var actual = SkillMappingNativeFileSystem.ReadJunction(target);
                if (!MatchesOwnedJunction(actual, owned) ||
                    !SkillMappingNativeFileSystem.PathsEqual(actual.Target, fullSource))
                {
                    return Conflict("技能目标链接的身份或目标已变化；网关不会接管或删除它。");
                }

                if (!SkillDirectoryIdentity.TryGetPhysicalDirectoryIdentity(fullSource, out _))
                {
                    return new(
                        HarnessSkillEnablementStatus.Enabled,
                        true,
                        true,
                        "已确认此网关 junction 的身份和记录目标；源目录当前不可访问，仍可安全移除该映射。");
                }

                return new(
                    HarnessSkillEnablementStatus.Enabled,
                    true,
                    true,
                    "已通过网关托管的 Windows junction 映射到此 Harness。");
            }

            if (owned is not null)
            {
                if (TryInspectStagedEntry(owned))
                {
                    return new(
                        HarnessSkillEnablementStatus.Disabled,
                        false,
                        false,
                        "新增映射已暂存并等待 journal 后应用。");
                }

                return Conflict("已登记的技能映射既不在目标位置，也没有有效暂存链接。");
            }

            if (!SkillDirectoryIdentity.TryGetPhysicalDirectoryIdentity(fullSource, out _))
            {
                return new(
                    HarnessSkillEnablementStatus.Unconfigured,
                    null,
                    false,
                    "源目录目前不存在；已检查目标位置，待目录建立后才能创建映射。");
            }

            return new(
                HarnessSkillEnablementStatus.Disabled,
                false,
                true,
                "目标位置空闲，当前未为此 Harness 创建技能映射。");
        }
        catch (Exception exception) when (IsConfigurationFailure(exception))
        {
            return new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                "无法安全检查技能映射：" + exception.Message);
        }
    }

    public SkillMappingEntry Prepare(string source)
    {
        var fullSource = SkillMappingNativeFileSystem.NormalizePath(source);
        _ = SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(fullSource);
        var target = GetTargetPath(fullSource);

        var inspection = Inspect(fullSource, null);
        if (inspection.Status is not HarnessSkillEnablementStatus.Disabled)
            throw new InvalidOperationException(inspection.Message ?? "当前技能无法安全准备映射。");

        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_root);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_stagingRoot);
        var rootAttributes = SkillMappingNativeFileSystem.TryGetAttributes(_root);
        if (rootAttributes is not null &&
            ((rootAttributes.Value & FileAttributes.Directory) == 0 ||
             (rootAttributes.Value & FileAttributes.ReparsePoint) != 0))
        {
            throw new IOException("Harness 扫描根目录不是普通目录。");
        }

        Directory.CreateDirectory(_stagingRoot);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_stagingRoot);

        var staging = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N"));
        string? stagedIdentity = null;
        try
        {
            SkillMappingNativeFileSystem.CreateJunction(staging, fullSource);
            var junction = SkillMappingNativeFileSystem.ReadJunction(staging);
            stagedIdentity = junction.Identity;
            if (!SkillMappingNativeFileSystem.PathsEqual(junction.Target, fullSource))
                throw new IOException("暂存 junction 的目标校验失败。");

            return new SkillMappingEntry(Harness, fullSource, target, junction.Identity, staging);
        }
        catch
        {
            TryRemoveUnjournaledStage(staging, fullSource, stagedIdentity);
            throw;
        }
    }

    public void Add(SkillMappingEntry entry)
    {
        ValidateOwnedShape(entry, entry.Source, entry.Target, allowNull: false);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_root);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(entry.Staging!, includeLeaf: false);

        var targetAttributes = SkillMappingNativeFileSystem.TryGetAttributes(entry.Target);
        if (targetAttributes is not null)
        {
            var finalJunction = SkillMappingNativeFileSystem.ReadJunction(entry.Target);
            if (!MatchesOwnedJunction(finalJunction, entry) ||
                !SkillMappingNativeFileSystem.PathsEqual(finalJunction.Target, entry.Source))
            {
                throw new IOException("技能目标位置已被其他对象占用，新增映射已停止。");
            }

            if (SkillMappingNativeFileSystem.TryGetAttributes(entry.Staging!) is not null)
                throw new IOException("目标与暂存位置同时存在；为避免误删，映射未更改。");
            return;
        }

        var stagedAttributes = SkillMappingNativeFileSystem.TryGetAttributes(entry.Staging!);
        if (stagedAttributes is null)
            throw new IOException("找不到已 journal 的暂存 junction，无法恢复新增映射。");

        var stagedJunction = SkillMappingNativeFileSystem.ReadJunction(entry.Staging!);
        if (!MatchesOwnedJunction(stagedJunction, entry) ||
            !SkillMappingNativeFileSystem.PathsEqual(stagedJunction.Target, entry.Source))
        {
            throw new IOException("暂存 junction 的身份或目标已变化，新增映射已停止。");
        }

        _ = SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(entry.Source);
        Directory.CreateDirectory(_root);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_root);
        var createdRootAttributes = SkillMappingNativeFileSystem.TryGetAttributes(_root);
        if (createdRootAttributes is null ||
            (createdRootAttributes.Value & FileAttributes.Directory) == 0 ||
            (createdRootAttributes.Value & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Harness 扫描根目录无法安全创建或已变为链接。");
        }

        if (SkillMappingNativeFileSystem.TryGetAttributes(entry.Target) is not null)
            throw new IOException("技能目标位置在新增期间被占用，暂存映射仍保留供安全恢复。");

        if (!SkillMappingNativeFileSystem.MovePath(entry.Staging!, entry.Target))
        {
            var error = Marshal.GetLastWin32Error();
            var lateTarget = SkillMappingNativeFileSystem.TryGetAttributes(entry.Target);
            if (lateTarget is not null)
            {
                var lateJunction = SkillMappingNativeFileSystem.ReadJunction(entry.Target);
                if (MatchesOwnedJunction(lateJunction, entry) &&
                    SkillMappingNativeFileSystem.PathsEqual(lateJunction.Target, entry.Source))
                    return;
            }
            throw new Win32Exception(error, "无法将暂存 junction 原子移入 Harness 扫描目录。");
        }

        var moved = SkillMappingNativeFileSystem.ReadJunction(entry.Target);
        if (!MatchesOwnedJunction(moved, entry) ||
            !SkillMappingNativeFileSystem.PathsEqual(moved.Target, entry.Source))
        {
            throw new IOException("移动后的 junction 身份或目标校验失败。");
        }
    }

    public void Remove(SkillMappingEntry entry)
    {
        ValidateOwnedShape(entry, entry.Source, entry.Target, allowNull: false);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_root);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(entry.Staging!, includeLeaf: false);

        var targetExists = SkillMappingNativeFileSystem.TryGetAttributes(entry.Target) is not null;
        var stageExists = SkillMappingNativeFileSystem.TryGetAttributes(entry.Staging!) is not null;
        if (targetExists && stageExists)
            throw new IOException("目标与暂存位置同时存在；为避免误删，未移除任何对象。");

        if (targetExists)
        {
            var junction = SkillMappingNativeFileSystem.ReadJunction(entry.Target);
            if (!MatchesOwnedJunction(junction, entry) ||
                !SkillMappingNativeFileSystem.PathsEqual(junction.Target, entry.Source))
            {
                throw new IOException("目标链接的实际身份、reparse tag 或目标与 journal 不符，拒绝移除。");
            }
            SkillMappingNativeFileSystem.RemoveJunction(entry.Target, entry.Identity, entry.Source);
        }

        if (stageExists)
        {
            var junction = SkillMappingNativeFileSystem.ReadJunction(entry.Staging!);
            if (!MatchesOwnedJunction(junction, entry) ||
                !SkillMappingNativeFileSystem.PathsEqual(junction.Target, entry.Source))
            {
                throw new IOException("暂存链接的实际身份、reparse tag 或目标与 journal 不符，拒绝移除。");
            }
            SkillMappingNativeFileSystem.RemoveJunction(entry.Staging!, entry.Identity, entry.Source);
        }
    }

    public void CancelAdd(SkillMappingEntry entry) => Remove(entry);

    private string GetTargetPath(string source)
    {
        var name = Path.GetFileName(source);
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            throw new ArgumentException("源目录必须有有效的最后一级目录名。", nameof(source));
        return SkillMappingNativeFileSystem.NormalizePath(Path.Combine(_root, name));
    }

    private void ValidateOwnedShape(
        SkillMappingEntry? entry,
        string source,
        string target,
        bool allowNull)
    {
        if (entry is null)
        {
            if (allowNull) return;
            throw new ArgumentNullException(nameof(entry));
        }

        if (entry.Harness != Harness ||
            !SkillMappingNativeFileSystem.PathsEqual(entry.Source, source) ||
            !SkillMappingNativeFileSystem.PathsEqual(entry.Target, target) ||
            !SkillMappingNativeFileSystem.IsValidNativeIdentity(entry.Identity) ||
            string.IsNullOrWhiteSpace(entry.Staging) ||
            !SkillMappingNativeFileSystem.PathsEqual(
                Path.GetDirectoryName(SkillMappingNativeFileSystem.NormalizePath(entry.Staging))!,
                _stagingRoot))
        {
            throw new InvalidOperationException("技能映射 journal 与当前 Harness、源、目标或暂存目录不匹配。");
        }
    }

    private bool TryInspectStagedEntry(SkillMappingEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Staging)) return false;
        var stageAttributes = SkillMappingNativeFileSystem.TryGetAttributes(entry.Staging);
        if (stageAttributes is null ||
            (stageAttributes.Value & FileAttributes.ReparsePoint) == 0 ||
            (stageAttributes.Value & FileAttributes.Directory) == 0)
            return false;

        var junction = SkillMappingNativeFileSystem.ReadJunction(entry.Staging);
        return MatchesOwnedJunction(junction, entry) &&
            SkillMappingNativeFileSystem.PathsEqual(junction.Target, entry.Source);
    }

    private static bool MatchesOwnedJunction(
        SkillMappingNativeFileSystem.JunctionInfo junction,
        SkillMappingEntry entry) =>
        string.Equals(junction.Identity, entry.Identity, StringComparison.OrdinalIgnoreCase);

    private static HarnessSkillEnablement Conflict(string message) =>
        new(HarnessSkillEnablementStatus.Conflict, null, false, message);

    private static bool IsConfigurationFailure(Exception exception) =>
        exception is ArgumentException or IOException or UnauthorizedAccessException or
            Win32Exception or NotSupportedException or InvalidOperationException;

    private static void TryRemoveUnjournaledStage(string stage, string target, string? expectedIdentity)
    {
        if (string.IsNullOrWhiteSpace(expectedIdentity)) return;
        try
        {
            if (SkillMappingNativeFileSystem.TryGetAttributes(stage) is null) return;
            var junction = SkillMappingNativeFileSystem.ReadJunction(stage);
            if (string.Equals(junction.Identity, expectedIdentity, StringComparison.OrdinalIgnoreCase) &&
                SkillMappingNativeFileSystem.PathsEqual(junction.Target, target))
                SkillMappingNativeFileSystem.RemoveJunction(stage, expectedIdentity, target);
        }
        catch (Exception exception) when (IsConfigurationFailure(exception))
        {
        }
    }
}

internal sealed class AntigravitySkillMappingAdapter : ISkillHarnessMappingAdapter
{
    private const string StagePrefix = "antigravity-map-v1:";
    private const string IdentityPrefix = "json-entry:";
    private const int MaximumConfigBytes = 4 * 1024 * 1024;
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private readonly string _manifestPath;

    public AntigravitySkillMappingAdapter(string manifestPath)
    {
        _manifestPath = SkillMappingNativeFileSystem.NormalizePath(manifestPath);
        if (string.IsNullOrWhiteSpace(Path.GetFileName(_manifestPath)))
            throw new ArgumentException("Antigravity skills.json 文件路径无效。", nameof(manifestPath));
    }

    public SkillHarnessKind Harness => SkillHarnessKind.Antigravity;
    public string Root => Path.GetDirectoryName(_manifestPath) ?? _manifestPath;

    public HarnessSkillEnablement Inspect(string source, SkillMappingEntry? owned)
    {
        try
        {
            var fullSource = SkillMappingNativeFileSystem.NormalizePath(source);
            ValidateOwnedShape(owned, fullSource, allowNull: true);
            var snapshot = ReadSnapshot();
            if (!TryParse(snapshot.Text, out var root, out var parseError))
            {
                return new(
                    HarnessSkillEnablementStatus.InvalidConfiguration,
                    null,
                    false,
                    parseError);
            }

            var analysis = Analyze(root, fullSource);
            if (analysis.Error is not null)
                return Conflict(analysis.Error);

            if (analysis.ExactEntries.Count > 0)
            {
                if (analysis.ExactEntries.Count != 1)
                    return Conflict("Antigravity skills.json 中存在多个指向此源目录的 exact entries。");
                if (owned is null)
                    return Conflict("Antigravity skills.json 已有未登记的 exact entry；为保护现有规则，不会接管。");

                var entryIdentity = GetEntryIdentity(analysis.ExactEntries[0]);
                if (!string.Equals(entryIdentity, owned.Identity, StringComparison.Ordinal))
                    return Conflict("Antigravity exact entry 已被编辑；网关不会覆盖或删除修改后的规则。");
                if (analysis.IsExcluded)
                    return new(HarnessSkillEnablementStatus.Shadowed, true, true,
                        "网关入口已登记，但 Antigravity 的 exclude 规则会隐藏它。");
                if (analysis.IsIncludedByDirectory)
                {
                    return new(
                        HarnessSkillEnablementStatus.Shadowed,
                        true,
                        true,
                        "已启用的 exact entry 之外还有 directory entry 包含此技能；禁用 exact entry 不会隐藏目录来源。");
                }

                return new(
                    HarnessSkillEnablementStatus.Enabled,
                    true,
                    true,
                    "已通过 Antigravity skills.json 的 exact entry 启用。");
            }

            if (owned is not null)
            {
                if (TryReadStageHashes(owned.Staging, out var beforeHash, out _) &&
                    string.Equals(snapshot.Hash, beforeHash, StringComparison.Ordinal))
                {
                    return new(
                        HarnessSkillEnablementStatus.Disabled,
                        false,
                        true,
                        "新增规则已 journal，配置仍处于写入前快照，可安全重试。");
                }
                return Conflict("已登记的 Antigravity 映射在配置中缺失或配置快照已变化。");
            }

            if (analysis.IsExcluded)
            {
                return new(
                    HarnessSkillEnablementStatus.Disabled,
                    false,
                    false,
                    "Antigravity 的 exclude 规则会隐藏此技能；需先调整该规则。");
            }

            if (analysis.IsIncludedByDirectory)
            {
                return new(
                    HarnessSkillEnablementStatus.Shadowed,
                    false,
                    false,
                    "网关入口未启用。此技能已被现有 directory entry 包含，网关不会改动该规则。");
            }

            return new(
                HarnessSkillEnablementStatus.Unconfigured,
                false,
                true,
                "当前配置没有包含此技能；启用时会按路径追加 exact entry。");
        }
        catch (Exception exception) when (IsConfigurationFailure(exception))
        {
            return new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                "无法安全检查 Antigravity skills.json：" + exception.Message);
        }
    }

    public SkillMappingEntry Prepare(string source)
    {
        var fullSource = SkillMappingNativeFileSystem.NormalizePath(source);
        var snapshot = ReadSnapshot();
        if (!TryParse(snapshot.Text, out var root, out var parseError))
            throw new InvalidOperationException(parseError);

        var analysis = Analyze(root, fullSource);
        if (analysis.Error is not null)
            throw new InvalidOperationException(analysis.Error);
        if (analysis.ExactEntries.Count > 0)
            throw new InvalidOperationException("Antigravity 已有 exact entry；网关不会接管或改写它。");
        if (analysis.OtherSameNameSource is not null)
            throw new InvalidOperationException("Antigravity skills.json 已配置另一个同名来源目录。");
        if (analysis.IsExcluded || analysis.IsIncludedByDirectory)
            throw new InvalidOperationException("现有 exclude 或 directory entry 已控制此技能；不会叠加另一条映射。");

        var afterRoot = root;
        var entries = EnsureEntries(afterRoot);
        var added = new JsonObject { ["path"] = fullSource };
        var identity = GetEntryIdentity(added);
        entries.Add(added);
        var afterText = Serialize(afterRoot, snapshot.Text);
        var afterHash = HashText(afterText, snapshot.Encoding);
        var stage = $"{StagePrefix}{snapshot.Hash}:{afterHash}";
        return new SkillMappingEntry(Harness, fullSource, fullSource, identity, stage);
    }

    public void Add(SkillMappingEntry entry)
    {
        ValidateOwnedShape(entry, entry.Source, allowNull: false);
        if (!TryReadStageHashes(entry.Staging, out var beforeHash, out var afterHash))
            throw new InvalidOperationException("Antigravity journal 缺少有效的写前/写后配置摘要。");

        var gate = Utf8ConfigFileIo.GetLock(_manifestPath);
        gate.Wait();
        try
        {
            var snapshot = ReadSnapshot();
            if (string.Equals(snapshot.Hash, afterHash, StringComparison.Ordinal))
            {
                if (HasExactlyOwnedEntry(snapshot.Text, entry))
                    return;
                throw new IOException("Antigravity 配置摘要匹配写后状态，但 exact entry 与 journal 不一致。");
            }

            if (!string.Equals(snapshot.Hash, beforeHash, StringComparison.Ordinal))
                throw new IOException("Antigravity skills.json 已偏离 journal 的写前和写后快照；为保护用户规则，未写入。");

            if (!TryParse(snapshot.Text, out var root, out var parseError))
                throw new InvalidDataException(parseError);

            var analysis = Analyze(root, entry.Source);
            if (analysis.Error is not null ||
                analysis.ExactEntries.Count != 0 ||
                analysis.OtherSameNameSource is not null ||
                analysis.IsExcluded ||
                analysis.IsIncludedByDirectory)
            {
                throw new IOException(analysis.Error ?? "Antigravity 当前规则与已 journal 的新增映射冲突。");
            }

            EnsureWritableManifestParent();
            var entries = EnsureEntries(root);
            var added = new JsonObject { ["path"] = entry.Source };
            if (!string.Equals(GetEntryIdentity(added), entry.Identity, StringComparison.Ordinal))
                throw new IOException("Antigravity journal 的 entry identity 与拟写入规则不匹配。");
            entries.Add(added);
            var updated = Serialize(root, snapshot.Text);
            if (!string.Equals(HashText(updated, snapshot.Encoding), afterHash, StringComparison.Ordinal))
                throw new IOException("Antigravity 写后摘要与 journal 不匹配，已停止写入。");

            var fileSnapshot = new Utf8ConfigFileSnapshot(
                snapshot.Path,
                snapshot.Text,
                snapshot.Hash,
                snapshot.Encoding);
            Utf8ConfigFileIo.AtomicWrite(fileSnapshot, updated, "skills.json", "skills.json");

            var written = ReadSnapshot();
            if (!string.Equals(written.Hash, afterHash, StringComparison.Ordinal) ||
                !HasExactlyOwnedEntry(written.Text, entry))
            {
                throw new IOException("Antigravity skills.json 写入后的快照校验失败。");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public void Remove(SkillMappingEntry entry)
    {
        ValidateOwnedShape(entry, entry.Source, allowNull: false);
        RemoveExactEntry(entry);
    }

    public void CancelAdd(SkillMappingEntry entry)
    {
        ValidateOwnedShape(entry, entry.Source, allowNull: false);
        if (!TryReadStageHashes(entry.Staging, out var beforeHash, out var afterHash))
            throw new InvalidOperationException("Antigravity journal 缺少有效的写前/写后配置摘要。");

        var gate = Utf8ConfigFileIo.GetLock(_manifestPath);
        gate.Wait();
        try
        {
            var snapshot = ReadSnapshot();
            if (string.Equals(snapshot.Hash, beforeHash, StringComparison.Ordinal))
                return;
            if (!string.Equals(snapshot.Hash, afterHash, StringComparison.Ordinal))
                throw new IOException("Antigravity skills.json 已偏离待新增映射的写前和写后快照；为保护外部规则，未撤销。");

            if (!TryParse(snapshot.Text, out var root, out var parseError))
                throw new InvalidDataException(parseError);

            var analysis = Analyze(root, entry.Source);
            if (analysis.Error is not null ||
                analysis.ExactEntries.Count != 1 ||
                !string.Equals(GetEntryIdentity(analysis.ExactEntries[0]), entry.Identity, StringComparison.Ordinal))
            {
                throw new IOException(analysis.Error ?? "待取消的 Antigravity exact entry 不再与 journal 相符。");
            }

            RemoveExactEntryFromSnapshot(snapshot, root, analysis.ExactEntries[0]);
        }
        finally
        {
            gate.Release();
        }
    }

    private void RemoveExactEntry(SkillMappingEntry entry)
    {
        var gate = Utf8ConfigFileIo.GetLock(_manifestPath);
        gate.Wait();
        try
        {
            var snapshot = ReadSnapshot();
            if (!TryParse(snapshot.Text, out var root, out var parseError))
                throw new InvalidDataException(parseError);

            var analysis = Analyze(root, entry.Source);
            if (analysis.ExactEntries.Count == 0)
                return;

            if (analysis.ExactEntries.Count != 1 ||
                !string.Equals(GetEntryIdentity(analysis.ExactEntries[0]), entry.Identity, StringComparison.Ordinal))
            {
                throw new IOException(analysis.Error ?? "Antigravity exact entry 已被编辑或重复；网关不会删除它。");
            }

            RemoveExactEntryFromSnapshot(snapshot, root, analysis.ExactEntries[0]);
        }
        finally
        {
            gate.Release();
        }
    }

    private void RemoveExactEntryFromSnapshot(Snapshot snapshot, JsonObject root, JsonObject exactEntry)
    {
        var entries = root["entries"] as JsonArray
            ?? throw new InvalidDataException("Antigravity skills.json 的 entries 字段无效。");
        var index = FindNodeIndex(entries, exactEntry);
        if (index < 0)
            throw new IOException("无法定位 Antigravity exact entry。");

        entries.RemoveAt(index);
        if (entries.Count == 0)
            root.Remove("entries");
        var updated = Serialize(root, snapshot.Text);
        EnsureWritableManifestParent();
        var fileSnapshot = new Utf8ConfigFileSnapshot(
            snapshot.Path,
            snapshot.Text,
            snapshot.Hash,
            snapshot.Encoding);
        Utf8ConfigFileIo.AtomicWrite(fileSnapshot, updated, "skills.json", "skills.json");
    }

    private Snapshot ReadSnapshot()
    {
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_manifestPath);
        var file = Utf8ConfigFileIo.Read(_manifestPath, "skills.json");
        return new(file.Path, file.Text, file.Hash, file.Encoding);
    }

    private void EnsureWritableManifestParent()
    {
        var parent = Path.GetDirectoryName(_manifestPath)
            ?? throw new InvalidOperationException("Antigravity 配置目录路径无效。");
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(parent);
        Directory.CreateDirectory(parent);
        SkillMappingNativeFileSystem.EnsureNoReparseAncestors(_manifestPath);
    }

    private bool HasExactlyOwnedEntry(string? text, SkillMappingEntry entry)
    {
        if (!TryParse(text, out var root, out _)) return false;
        var analysis = Analyze(root, entry.Source);
        return analysis.Error is null &&
            analysis.ExactEntries.Count == 1 &&
            string.Equals(GetEntryIdentity(analysis.ExactEntries[0]), entry.Identity, StringComparison.Ordinal);
    }

    private Analysis Analyze(JsonObject root, string source)
    {
        var name = Path.GetFileName(source);
        var configDirectory = Root;
        var exact = new List<JsonObject>();
        var sameName = new List<string>();
        var directoryIncludes = new List<string>();
        var directoryExcludes = new List<string>();
        string? error = null;

        if (ContainsString(root["exclude"] as JsonArray, name))
            directoryExcludes.Add("顶层 exclude");

        if (root["entries"] is JsonArray entries)
        {
            foreach (var node in entries)
            {
                if (node is not JsonObject rule ||
                    !TryReadString(rule, "path", out var rawPath) ||
                    !TryResolveEntryPath(rawPath, out var configuredPath))
                {
                    continue;
                }

                var isDirectoryRule = IsStrictChildPath(configuredPath, source);
                if (SkillMappingNativeFileSystem.PathsEqual(configuredPath, source))
                {
                    exact.Add(rule);
                    continue;
                }

                if (!isDirectoryRule &&
                    string.Equals(Path.GetFileName(configuredPath), name, StringComparison.OrdinalIgnoreCase))
                    sameName.Add(configuredPath);

                if (!isDirectoryRule)
                    continue;

                var excludes = ContainsString(rule["exclude"] as JsonArray, name);
                var includeOnly = rule["include_only"] as JsonArray;
                var includes = !excludes &&
                    (includeOnly is null || ContainsString(includeOnly, name));

                if (excludes && includeOnly is not null && ContainsString(includeOnly, name))
                {
                    error = "Antigravity directory entry 的 include_only 与 exclude 同时包含此技能。";
                    continue;
                }
                if (excludes) directoryExcludes.Add(configuredPath);
                if (includes) directoryIncludes.Add(configuredPath);
            }
        }

        if (directoryIncludes.Count > 0 && directoryExcludes.Count > 0)
            error ??= "Antigravity 中多个 directory rules 对此技能有相反的包含/排除结果。";
        if (exact.Count > 1)
            error ??= "Antigravity skills.json 中存在多个 exact entries 指向此源目录。";
        if (sameName.Count > 0)
            error ??= "Antigravity skills.json 中存在同名但来源不同的技能目录。";

        return new Analysis(
            exact,
            sameName.FirstOrDefault(),
            directoryIncludes.Count > 0,
            directoryExcludes.Count > 0,
            error);
    }

    private static bool TryParse(string? text, out JsonObject root, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            root = new JsonObject();
            return true;
        }

        try
        {
            if (text.Length > MaximumConfigBytes)
            {
                root = new JsonObject();
                error = "Antigravity skills.json 超过 4 MiB 上限。";
                return false;
            }

            if (JsonNode.Parse(text, documentOptions: DocumentOptions) is not JsonObject parsed)
            {
                root = new JsonObject();
                error = "Antigravity skills.json 根节点必须是对象。";
                return false;
            }

            if (!ValidateStringArray(parsed, "exclude", out error))
            {
                root = parsed;
                return false;
            }

            if (parsed["entries"] is not null && parsed["entries"] is not JsonArray)
            {
                root = parsed;
                error = "Antigravity skills.json 的 entries 必须是数组。";
                return false;
            }

            if (parsed["entries"] is JsonArray entries)
            {
                foreach (var node in entries)
                {
                    if (node is not JsonObject rule ||
                        !TryReadString(rule, "path", out _) ||
                        !ValidateStringArray(rule, "exclude", out error) ||
                        !ValidateStringArray(rule, "include_only", out error))
                    {
                        root = parsed;
                        error ??= "Antigravity entries 项必须是包含有效 path 字符串的对象。";
                        return false;
                    }
                }
            }

            root = parsed;
            return true;
        }
        catch (JsonException exception)
        {
            root = new JsonObject();
            error = "Antigravity skills.json 不是有效 JSON：" + exception.Message;
            return false;
        }
    }

    private static bool ValidateStringArray(JsonObject obj, string name, out string? error)
    {
        error = null;
        if (!obj.TryGetPropertyValue(name, out var node) || node is null)
            return true;
        if (node is not JsonArray array)
        {
            error = $"Antigravity skills.json 的 {name} 必须是字符串数组。";
            return false;
        }

        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out _))
            {
                error = $"Antigravity skills.json 的 {name} 只能包含字符串。";
                return false;
            }
        }
        return true;
    }

    private static bool TryReadString(JsonObject obj, string name, out string value)
    {
        value = string.Empty;
        return obj.TryGetPropertyValue(name, out var node) &&
            node is JsonValue jsonValue &&
            jsonValue.TryGetValue<string>(out var raw) &&
            !string.IsNullOrWhiteSpace(raw) &&
            (value = raw.Trim()).Length > 0;
    }

    private bool TryResolveEntryPath(string rawPath, out string normalized) =>
        TryResolveEntryPathCore(Root, rawPath, out normalized);

    private static bool TryResolveEntryPathCore(string configDirectory, string rawPath, out string normalized)
    {
        normalized = string.Empty;
        var value = rawPath.Trim();
        if (value.StartsWith('~')) return false;
        try
        {
            var combined = Path.IsPathRooted(value) ? value : Path.Combine(configDirectory, value);
            normalized = SkillMappingNativeFileSystem.NormalizePath(combined);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsStrictChildPath(string parent, string child)
    {
        if (SkillMappingNativeFileSystem.PathsEqual(parent, child)) return false;
        var relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relative) &&
            relative != "." &&
            !relative.Equals("..", StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool ContainsString(JsonArray? array, string value)
    {
        if (array is null) return false;
        foreach (var node in array)
        {
            if (node is JsonValue item &&
                item.TryGetValue<string>(out var text) &&
                string.Equals(text, value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static JsonArray EnsureEntries(JsonObject root)
    {
        if (root["entries"] is JsonArray entries) return entries;
        var created = new JsonArray();
        root["entries"] = created;
        return created;
    }

    private static string GetEntryIdentity(JsonObject entry)
    {
        var canonical = entry.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        return IdentityPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string Serialize(JsonObject root, string? originalText)
    {
        var json = root.ToJsonString(SerializerOptions);
        var newline = originalText?.Contains("\r\n", StringComparison.Ordinal) == true ? "\r\n" : "\n";
        if (newline == "\n")
            json = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        else if (!json.Contains("\r\n", StringComparison.Ordinal))
            json = json.Replace("\n", "\r\n", StringComparison.Ordinal);

        if (originalText is null || originalText.EndsWith('\n') || originalText.EndsWith('\r'))
            json += newline;
        return json;
    }

    private static string HashText(string text, Encoding encoding)
    {
        var preamble = encoding.GetPreamble();
        var content = encoding.GetBytes(text);
        var bytes = new byte[preamble.Length + content.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(content, 0, bytes, preamble.Length, content.Length);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static bool TryReadStageHashes(string? stage, out string beforeHash, out string afterHash)
    {
        beforeHash = string.Empty;
        afterHash = string.Empty;
        if (stage is null || !stage.StartsWith(StagePrefix, StringComparison.Ordinal))
            return false;
        var parts = stage[StagePrefix.Length..].Split(':');
        if (parts.Length != 2 || !IsValidSnapshotHash(parts[0]) || !IsValidSnapshotHash(parts[1]))
            return false;
        beforeHash = parts[0];
        afterHash = parts[1];
        return true;
    }

    private static bool IsValidSnapshotHash(string value) =>
        value == "missing" ||
        (value.Length == 64 && value.All(static c => char.IsAsciiHexDigit(c)));

    private void ValidateOwnedShape(SkillMappingEntry? entry, string source, bool allowNull)
    {
        if (entry is null)
        {
            if (allowNull) return;
            throw new ArgumentNullException(nameof(entry));
        }

        if (entry.Harness != Harness ||
            !SkillMappingNativeFileSystem.PathsEqual(entry.Source, source) ||
            !SkillMappingNativeFileSystem.PathsEqual(entry.Target, source) ||
            entry.Identity is null ||
            !entry.Identity.StartsWith(IdentityPrefix, StringComparison.Ordinal) ||
            !TryReadStageHashes(entry.Staging, out _, out _))
        {
            throw new InvalidOperationException("Antigravity journal 与当前 source、target 或 entry identity 不匹配。");
        }
    }

    private static int FindNodeIndex(JsonArray array, JsonNode target)
    {
        for (var i = 0; i < array.Count; i++)
        {
            if (ReferenceEquals(array[i], target)) return i;
        }
        return -1;
    }

    private static bool IsConfigurationFailure(Exception exception) =>
        exception is ArgumentException or IOException or UnauthorizedAccessException or
            Win32Exception or NotSupportedException or InvalidOperationException;

    private static HarnessSkillEnablement Conflict(string message) =>
        new(HarnessSkillEnablementStatus.Conflict, null, false, message);

    private sealed record Snapshot(string Path, string? Text, string Hash, Encoding Encoding);
    private sealed record Analysis(
        IReadOnlyList<JsonObject> ExactEntries,
        string? OtherSameNameSource,
        bool IsIncludedByDirectory,
        bool IsExcluded,
        string? Error);
}

internal static class SkillMappingNativeFileSystem
{
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint OpenExisting = 3;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeTagInfoClass = 9;
    private const uint FileIdInfoClass = 18;
    private const uint FileDispositionInfoClass = 4;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint MoveFileWriteThrough = 0x00000008;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAlreadyExists = 183;
    private const int MaximumReparseData = 16 * 1024;

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
    }

    public static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsPathWithin(string candidate, string parent)
    {
        var fullCandidate = NormalizePath(candidate);
        var fullParent = NormalizePath(parent);
        if (PathsEqual(fullCandidate, fullParent)) return true;
        var relative = Path.GetRelativePath(fullParent, fullCandidate);
        return !Path.IsPathRooted(relative) &&
            relative != "." &&
            !relative.Equals("..", StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static bool IsValidNativeIdentity(string? identity) =>
        identity is { Length: 49 } &&
        identity[16] == ':' &&
        identity.AsSpan(0, 16).ToString().All(char.IsAsciiHexDigit) &&
        identity.AsSpan(17).ToString().All(char.IsAsciiHexDigit);

    public static string GetPhysicalDirectoryIdentity(string path)
    {
        var fullPath = NormalizePath(path);
        EnsureNoReparseAncestors(fullPath);
        using var handle = OpenPath(fullPath, GenericRead | FileReadAttributes);
        var attributes = ReadAttributeTag(handle);
        if ((attributes.FileAttributes & (uint)FileAttributes.Directory) == 0)
            throw new IOException("源路径不是目录。");
        if ((attributes.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("源目录本身是 reparse point，未跟随读取其身份。");
        return ReadFileIdentity(handle);
    }

    public static bool IsMissingPath(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException ||
        exception is Win32Exception win32 &&
            win32.NativeErrorCode is ErrorFileNotFound or ErrorPathNotFound;

    public static FileAttributes? TryGetAttributes(string path)
    {
        var nativePath = ToExtendedPath(NormalizePath(path));
        var attributes = GetFileAttributesW(nativePath);
        if (attributes != InvalidFileAttributes)
            return (FileAttributes)attributes;

        var error = Marshal.GetLastWin32Error();
        if (error is ErrorFileNotFound or ErrorPathNotFound)
            return null;
        throw new Win32Exception(error, $"无法读取路径属性：{path}");
    }

    public static void EnsureNoReparseAncestors(string path, bool includeLeaf = true)
    {
        var current = NormalizePath(path);
        if (!includeLeaf)
            current = Path.GetDirectoryName(current)
                ?? throw new IOException("无法解析路径父目录。");

        while (true)
        {
            var attributes = TryGetAttributes(current);
            if (attributes is not null && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException($"路径祖先是 reparse point，已拒绝访问：{current}");

            var parent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrEmpty(parent) ||
                string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
    }

    public static JunctionInfo ReadJunction(string path)
    {
        var fullPath = NormalizePath(path);
        EnsureNoReparseAncestors(fullPath, includeLeaf: false);
        using var handle = OpenPath(fullPath, GenericRead | FileReadAttributes);
        return ReadJunction(handle);
    }

    public static JunctionInfo ReadJunction(SafeFileHandle handle)
    {
        var attributes = ReadAttributeTag(handle);
        if ((attributes.FileAttributes & (uint)FileAttributes.Directory) == 0 ||
            (attributes.FileAttributes & (uint)FileAttributes.ReparsePoint) == 0 ||
            attributes.ReparseTag != IoReparseTagMountPoint)
        {
            throw new IOException("路径不是 Windows mount-point junction。");
        }

        var identity = ReadFileIdentity(handle);
        var buffer = new byte[MaximumReparseData];
        if (!DeviceIoControl(
                handle,
                FsctlGetReparsePoint,
                IntPtr.Zero,
                0,
                buffer,
                (uint)buffer.Length,
                out var bytesReturned,
                IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取 junction 的 reparse data。");
        }

        if (bytesReturned < 16 ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4)) != IoReparseTagMountPoint)
        {
            throw new InvalidDataException("Junction reparse data 无效。");
        }

        var dataLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4, 2));
        var totalLength = 8 + dataLength;
        if (dataLength < 8 || totalLength > bytesReturned)
            throw new InvalidDataException("Junction reparse data 长度无效。");

        var substituteOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(8, 2));
        var substituteLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(10, 2));
        var pathBufferLength = totalLength - 16;
        if ((substituteLength & 1) != 0 ||
            substituteOffset + substituteLength > pathBufferLength)
            throw new InvalidDataException("Junction substitute name 边界无效。");

        var substitute = Encoding.Unicode.GetString(
            buffer,
            16 + substituteOffset,
            substituteLength);
        var normalizedTarget = NormalizeJunctionTarget(substitute);
        return new(identity, normalizedTarget);
    }

    public static void CreateJunction(string path, string target)
    {
        var fullPath = NormalizePath(path);
        var fullTarget = NormalizePath(target);
        EnsureNoReparseAncestors(fullPath, includeLeaf: false);
        EnsureNoReparseAncestors(fullTarget);
        EnsureJunctionTargetSupported(fullTarget);
        if (TryGetAttributes(fullPath) is not null)
            throw new IOException("暂存 junction 路径已存在。");

        if (!CreateDirectoryW(ToExtendedPath(fullPath), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建 junction 暂存目录。");

        try
        {
            using var handle = OpenPath(fullPath, GenericWrite | FileReadAttributes);
            var data = BuildMountPointData(fullTarget);
            if (!DeviceIoControl(
                    handle,
                    FsctlSetReparsePoint,
                    data,
                    (uint)data.Length,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法设置 Windows junction reparse data。");
            }

            var created = ReadJunction(fullPath);
            if (!PathsEqual(created.Target, fullTarget))
                throw new IOException("新建 junction 的目标校验失败。");
        }
        catch
        {
            try
            {
                var attributes = TryGetAttributes(fullPath);
                if (attributes is not null &&
                    (attributes.Value & FileAttributes.ReparsePoint) != 0)
                    RemoveDirectoryW(ToExtendedPath(fullPath));
                else
                    RemoveDirectoryW(ToExtendedPath(fullPath));
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    public static bool MovePath(string source, string target) =>
        MoveFileExW(
            ToExtendedPath(NormalizePath(source)),
            ToExtendedPath(NormalizePath(target)),
            MoveFileWriteThrough);

    public static void RemoveJunction(string path, string expectedIdentity, string expectedTarget)
    {
        var fullPath = NormalizePath(path);
        EnsureNoReparseAncestors(fullPath, includeLeaf: false);
        using var handle = OpenPath(fullPath, DeleteAccess | GenericRead | FileReadAttributes);
        var junction = ReadJunction(handle);
        if (!string.Equals(junction.Identity, expectedIdentity, StringComparison.OrdinalIgnoreCase) ||
            !PathsEqual(junction.Target, expectedTarget))
        {
            throw new IOException("待移除 junction 的实际身份或目标已变化。");
        }

        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        if (!SetFileInformationByHandle(
                handle,
                FileDispositionInfoClass,
                ref disposition,
                (uint)Marshal.SizeOf<FileDispositionInfo>()))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法移除已验证的 junction。");
        }
    }

    private static SafeFileHandle OpenPath(string path, uint access)
    {
        var handle = CreateFileW(ToExtendedPath(path), access,
            FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, $"无法打开路径：{path}（Win32 {error}）。");
    }

    private static FileAttributeTagInfo ReadAttributeTag(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(
                handle,
                FileAttributeTagInfoClass,
                out FileAttributeTagInfo info,
                (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取文件属性和 reparse tag。");
        }
        return info;
    }

    private static string ReadFileIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(
                handle,
                FileIdInfoClass,
                out FileIdInfo info,
                (uint)Marshal.SizeOf<FileIdInfo>()))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取 native file id。");
        }
        return $"{info.VolumeSerialNumber:X16}:{info.FileIdHigh:X16}{info.FileIdLow:X16}";
    }

    private static byte[] BuildMountPointData(string target)
    {
        var substituteName = @"\??\" + target;
        var substituteBytes = Encoding.Unicode.GetBytes(substituteName);
        var printBytes = Encoding.Unicode.GetBytes(target);
        var dataLength = checked(8 + substituteBytes.Length + sizeof(char) + printBytes.Length + sizeof(char));
        if (dataLength > ushort.MaxValue)
            throw new PathTooLongException("Junction 目标路径过长。");

        var buffer = new byte[8 + dataLength];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), (ushort)dataLength);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10, 2), (ushort)substituteBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12, 2), (ushort)(substituteBytes.Length + sizeof(char)));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14, 2), (ushort)printBytes.Length);
        Buffer.BlockCopy(substituteBytes, 0, buffer, 16, substituteBytes.Length);
        Buffer.BlockCopy(printBytes, 0, buffer, 16 + substituteBytes.Length + sizeof(char), printBytes.Length);
        return buffer;
    }

    private static string NormalizeJunctionTarget(string substitute)
    {
        string path;
        if (substitute.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + substitute[8..];
        else if (substitute.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
            path = substitute[4..];
        else if (substitute.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + substitute[8..];
        else if (substitute.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            path = substitute[4..];
        else
            path = substitute;
        return NormalizePath(path);
    }

    private static void EnsureJunctionTargetSupported(string target)
    {
        var root = Path.GetPathRoot(target);
        if (string.IsNullOrWhiteSpace(root) ||
            target.StartsWith(@"\\", StringComparison.Ordinal) ||
            !char.IsAsciiLetter(root[0]))
        {
            throw new NotSupportedException("Junction 映射仅支持本地盘符路径作为源目录。");
        }
    }

    private static string ToExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    private static bool GetFileInformationByHandleEx(
        SafeFileHandle handle,
        uint infoClass,
        out FileAttributeTagInfo info,
        uint size) =>
        GetFileInformationByHandleExAttributeTag(handle, infoClass, out info, size);

    private static bool GetFileInformationByHandleEx(
        SafeFileHandle handle,
        uint infoClass,
        out FileIdInfo info,
        uint size) =>
        GetFileInformationByHandleExFileId(handle, infoClass, out info, size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    internal sealed record JunctionInfo(string Identity, string Target);

    [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetFileInformationByHandleExAttributeTag(
        SafeFileHandle hFile,
        uint fileInformationClass,
        out FileAttributeTagInfo lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetFileInformationByHandleExFileId(
        SafeFileHandle hFile,
        uint fileInformationClass,
        out FileIdInfo lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        uint fileInformationClass,
        ref FileDispositionInfo lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        [In] byte[] lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool RemoveDirectoryW(string lpPathName);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);
}
