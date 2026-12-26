using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Core;

/// <summary>Result of computing an Antigravity skills.json migration from a whole-directory junction to per-skill entries.</summary>
public sealed record AntigravityPerSkillMigrationResult(
    string UpdatedManifestText,
    IReadOnlyList<string> AddedEntryPaths,
    IReadOnlyList<string> ExcludedSkills,
    IReadOnlyList<string> RemovedExcludes,
    int PreservedEntryCount);

/// <summary>
/// Inspects and safely edits ~/.gemini/config/skills.json while preserving unrelated keys.
/// </summary>
public static class AntigravitySkillConfigEditor
{
    private static readonly JsonDocumentOptions StrictDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static HarnessSkillEnablement Inspect(
        string? manifestText,
        string geminiConfigDirectory,
        string skillsRootDirectory,
        string skillDirectory,
        string directoryName,
        bool isGlobalSkillsLinked,
        bool skillExistsInGlobalFolder = false,
        bool hasCliOverride = false,
        string? geminiSkillsAliasDirectory = null,
        string? userProfileDirectory = null,
        IReadOnlyList<string>? overrideLocations = null)
    {
        if (!TryParseManifest(manifestText, out var root, out var parseError))
        {
            return new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                parseError ?? "无法解析 Antigravity 的 skills.json 配置，未写入更改。");
        }

        var aliasDir = isGlobalSkillsLinked ? geminiSkillsAliasDirectory : null;
        if (!TryEvaluate(
                root,
                geminiConfigDirectory,
                skillsRootDirectory,
                skillDirectory,
                directoryName,
                isGlobalSkillsLinked,
                skillExistsInGlobalFolder,
                aliasDir,
                userProfileDirectory,
                out var evaluation,
                out var conflictMessage))
        {
            return new(
                HarnessSkillEnablementStatus.Conflict,
                null,
                false,
                conflictMessage);
        }

        var overrideNote = BuildOverrideNote(hasCliOverride, overrideLocations);

        if (evaluation.IsExcluded)
        {
            if (!isGlobalSkillsLinked && !skillExistsInGlobalFolder && evaluation.IsIncludedByEntry)
            {
                return new(
                    HarnessSkillEnablementStatus.Disabled,
                    false,
                    true,
                    "已通过 Antigravity skills.json 的 exclude 隐藏（存在保留的自定义或目录规则）。" + overrideNote);
            }

            if (isGlobalSkillsLinked)
            {
                return new(
                    HarnessSkillEnablementStatus.Disabled,
                    false,
                    true,
                    "已写入 Antigravity skills.json 的 exclude（整目录联接模式下部分界面仍可能显示；建议切换为逐技能映射）。" + overrideNote);
            }

            if (skillExistsInGlobalFolder)
            {
                return new(
                    HarnessSkillEnablementStatus.Disabled,
                    false,
                    true,
                    "已写入 Antigravity skills.json 的 exclude（~/.gemini/config/skills 中仍存在独立副本）。" + overrideNote);
            }

            return new(
                HarnessSkillEnablementStatus.Disabled,
                false,
                true,
                "已通过 Antigravity skills.json 的 exclude 隐藏。" + overrideNote);
        }

        if (evaluation.IsIncludedByFolder || evaluation.IsIncludedByEntry)
        {
            var status = evaluation.IsIncludedByEntry
                ? HarnessSkillEnablementStatus.Enabled
                : HarnessSkillEnablementStatus.Unconfigured;
            var reason = isGlobalSkillsLinked
                ? (evaluation.IsIncludedByEntry
                    ? "已在 Antigravity 配置中启用（整目录联接 ~/.agents/skills）。"
                    : "使用 Antigravity 默认设置（~/.gemini/config/skills 已整目录联接 ~/.agents/skills）。")
                : (skillExistsInGlobalFolder
                    ? "在 Antigravity 全局技能目录中启用（独立副本）。"
                    : "已通过 skills.json 的 entries 逐技能启用。");
            return new(status, true, true, reason + overrideNote);
        }

        var unconfiguredReason = isGlobalSkillsLinked
            ? "未加入 Antigravity（~/.gemini/config/skills 未关联 ~/.agents/skills）；开启后将按路径写入 entries。"
            : "未加入 Antigravity；开启后将在 skills.json 的 entries 中写入该技能路径。";
        return new(
            HarnessSkillEnablementStatus.Unconfigured,
            false,
            true,
            unconfiguredReason + overrideNote);
    }

    public static string SetEnabled(
        string? manifestText,
        string geminiConfigDirectory,
        string skillsRootDirectory,
        string skillDirectory,
        string directoryName,
        bool isGlobalSkillsLinked,
        bool skillExistsInGlobalFolder,
        bool enabled,
        string? geminiSkillsAliasDirectory = null,
        string? userProfileDirectory = null)
    {
        if (!TryParseManifest(manifestText, out var root, out var parseError))
        {
            throw new InvalidOperationException(parseError ?? "Antigravity 的 skills.json 格式无效，未写入更改。");
        }

        var aliasDir = isGlobalSkillsLinked ? geminiSkillsAliasDirectory : null;
        if (!TryEvaluate(
                root,
                geminiConfigDirectory,
                skillsRootDirectory,
                skillDirectory,
                directoryName,
                isGlobalSkillsLinked,
                skillExistsInGlobalFolder,
                aliasDir,
                userProfileDirectory,
                out _,
                out var conflictMessage))
        {
            throw new InvalidOperationException(conflictMessage ?? "Antigravity 的 skills.json 配置存在冲突，请先手动检查。");
        }

        var fullSkillDirectory = NormalizePath(skillDirectory);
        var fullSkillsRoot = NormalizePath(skillsRootDirectory);
        var fullConfigDir = NormalizePath(geminiConfigDirectory);
        var aliasRoot = string.IsNullOrWhiteSpace(aliasDir) ? null : NormalizePath(aliasDir);
        var aliasSkillDirectory = aliasRoot is null ? null : NormalizePath(Path.Combine(aliasRoot, directoryName));

        if (enabled)
        {
            RemoveFromStringArrayProperty(root, "exclude", directoryName);
            RemoveSkillFromEntryExcludes(root, fullConfigDir, fullSkillsRoot, aliasRoot, fullSkillDirectory, aliasSkillDirectory, directoryName, userProfileDirectory);

            var nowCoveredByRootOrFolder = isGlobalSkillsLinked ||
                skillExistsInGlobalFolder ||
                HasUncappedRootEntry(root, fullConfigDir, fullSkillsRoot, aliasRoot, directoryName, userProfileDirectory);
            var nowCoveredByDirect = HasDirectEntryForSkill(root, fullConfigDir, fullSkillDirectory, aliasSkillDirectory, directoryName, userProfileDirectory);

            if (!nowCoveredByRootOrFolder && !nowCoveredByDirect)
            {
                if (!TryAppendIncludeToRootIncludeOnly(root, fullConfigDir, fullSkillsRoot, aliasRoot, directoryName, userProfileDirectory))
                {
                    var entries = EnsureArrayProperty(root, "entries");
                    entries.Add(new JsonObject { ["path"] = Path.GetFullPath(skillDirectory) });
                }
            }
        }
        else
        {
            RemovePlainDirectEntries(root, fullConfigDir, fullSkillDirectory, aliasSkillDirectory, userProfileDirectory);
            var removedFromIncludeOnly = RemoveSkillFromRootIncludeOnly(root, fullConfigDir, fullSkillsRoot, aliasRoot, directoryName, userProfileDirectory);

            var hasInherits = root["inherits"] is JsonArray inherits && inherits.Count > 0;
            var hasCustomDirectEntry = HasDirectEntryWithExtraProperties(root, fullConfigDir, fullSkillDirectory, aliasSkillDirectory, userProfileDirectory);
            var hasRemainingRootInclusion = HasUncappedRootEntry(root, fullConfigDir, fullSkillsRoot, aliasRoot, directoryName, userProfileDirectory);
            var needsExclude = isGlobalSkillsLinked ||
                skillExistsInGlobalFolder ||
                hasInherits ||
                hasCustomDirectEntry ||
                hasRemainingRootInclusion ||
                removedFromIncludeOnly;

            if (needsExclude)
            {
                AddToStringArrayProperty(root, "exclude", directoryName);
            }
        }

        CleanupEmptyArrayProperty(root, "exclude");
        CleanupEmptyArrayProperty(root, "entries");

        return Serialize(root, manifestText);
    }

    public static AntigravityPerSkillMigrationResult BuildPerSkillMigration(
        string? manifestText,
        string geminiConfigDirectory,
        string geminiSkillsDirectory,
        string agentsSkillsRoot,
        IReadOnlyList<string> discoveredSkillDirectories,
        string? userProfileDirectory = null)
    {
        if (!TryParseManifest(manifestText, out var root, out var parseError))
        {
            throw new InvalidOperationException(parseError ?? "Antigravity 的 skills.json 格式无效，无法迁移。");
        }

        var fullConfigDir = NormalizePath(geminiConfigDirectory);
        var fullSkillsRoot = NormalizePath(agentsSkillsRoot);
        var fullAliasRoot = NormalizePath(geminiSkillsDirectory);

        var discovered = discoveredSkillDirectories
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => NormalizePath(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var discoveredNames = new HashSet<string>(
            discovered.Select(static path => Path.GetFileName(path)),
            StringComparer.OrdinalIgnoreCase);

        var excludedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root["exclude"] is JsonArray topExclude)
        {
            foreach (var item in topExclude)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name))
                {
                    excludedNames.Add(name.Trim());
                }
            }
        }

        var hasRootDirectoryRule = false;
        if (root["entries"] is JsonArray existingEntries)
        {
            foreach (var node in existingEntries)
            {
                if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                    continue;
                if (!TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved))
                    continue;
                if (string.Equals(resolved, fullSkillsRoot, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(resolved, fullAliasRoot, StringComparison.OrdinalIgnoreCase))
                {
                    hasRootDirectoryRule = true;
                    if (entry["exclude"] is JsonArray entryExclude)
                    {
                        foreach (var item in entryExclude)
                        {
                            if (item is JsonValue v && v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name))
                            {
                                excludedNames.Add(name.Trim());
                            }
                        }
                    }
                }
            }
        }

        var hasInherits = root["inherits"] is JsonArray inherits && inherits.Count > 0;
        var hasCustomSharedEntry = false;
        var coveredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preservedCount = 0;

        if (root["entries"] is JsonArray entriesToProcess)
        {
            for (var i = entriesToProcess.Count - 1; i >= 0; i--)
            {
                if (entriesToProcess[i] is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                {
                    preservedCount++;
                    continue;
                }

                if (!TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved))
                {
                    preservedCount++;
                    continue;
                }

                var isSharedChild = IsDirectChildOf(resolved, fullSkillsRoot) || IsDirectChildOf(resolved, fullAliasRoot);
                if (!isSharedChild)
                {
                    preservedCount++;
                    continue;
                }

                var childName = Path.GetFileName(resolved);
                if (entry.Count == 1)
                {
                    if (excludedNames.Contains(childName))
                    {
                        entriesToProcess.RemoveAt(i);
                        continue;
                    }

                    if (!coveredNames.Add(childName))
                    {
                        entriesToProcess.RemoveAt(i);
                        continue;
                    }

                    if (IsDirectChildOf(resolved, fullAliasRoot) && !IsDirectChildOf(resolved, fullSkillsRoot))
                    {
                        entry["path"] = Path.Combine(fullSkillsRoot, childName);
                    }

                    preservedCount++;
                }
                else
                {
                    hasCustomSharedEntry = true;
                    preservedCount++;
                    if (!excludedNames.Contains(childName) &&
                        !ContainsString(entry["exclude"] as JsonArray, childName) &&
                        (entry["include_only"] is not JsonArray includeOnly || ContainsString(includeOnly, childName)))
                    {
                        coveredNames.Add(childName);
                    }
                }
            }
        }

        var addedEntryPaths = new List<string>();
        var excludedSkills = new List<string>();
        var targetEntries = root["entries"] as JsonArray;

        foreach (var skillDir in discovered)
        {
            var name = Path.GetFileName(skillDir);
            if (excludedNames.Contains(name))
            {
                excludedSkills.Add(name);
                continue;
            }

            if (coveredNames.Contains(name) ||
                HasUncappedRootEntry(root, fullConfigDir, fullSkillsRoot, fullAliasRoot, name, userProfileDirectory))
            {
                continue;
            }

            targetEntries ??= EnsureArrayProperty(root, "entries");
            targetEntries.Add(new JsonObject { ["path"] = Path.GetFullPath(skillDir) });
            coveredNames.Add(name);
            addedEntryPaths.Add(Path.GetFullPath(skillDir));
        }

        var removedExcludes = new List<string>();
        if (!hasInherits && !hasRootDirectoryRule && !hasCustomSharedEntry && root["exclude"] is JsonArray topExcludeToClean)
        {
            for (var i = topExcludeToClean.Count - 1; i >= 0; i--)
            {
                if (topExcludeToClean[i] is JsonValue v && v.TryGetValue<string>(out var name) &&
                    discoveredNames.Contains(name.Trim()))
                {
                    removedExcludes.Add(name.Trim());
                    topExcludeToClean.RemoveAt(i);
                }
            }
            removedExcludes.Reverse();
        }

        CleanupEmptyArrayProperty(root, "exclude");
        CleanupEmptyArrayProperty(root, "entries");

        return new AntigravityPerSkillMigrationResult(
            Serialize(root, manifestText),
            addedEntryPaths,
            excludedSkills,
            removedExcludes,
            preservedCount);
    }

    public static string BuildRestoreLinkedDirectoryManifest(
        string? manifestText,
        string geminiConfigDirectory,
        string geminiSkillsDirectory,
        string agentsSkillsRoot,
        IReadOnlyList<string> discoveredSkillDirectories,
        string? userProfileDirectory = null)
    {
        if (!TryParseManifest(manifestText, out var root, out var parseError))
        {
            throw new InvalidOperationException(parseError ?? "Antigravity 的 skills.json 格式无效，无法恢复整目录联接。");
        }

        var fullConfigDir = NormalizePath(geminiConfigDirectory);
        var fullSkillsRoot = NormalizePath(agentsSkillsRoot);
        var fullAliasRoot = NormalizePath(geminiSkillsDirectory);

        var discovered = discoveredSkillDirectories
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => NormalizePath(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var disabledNames = new List<string>();
        foreach (var skillDir in discovered)
        {
            var name = Path.GetFileName(skillDir);
            if (!TryEvaluate(
                    root,
                    fullConfigDir,
                    fullSkillsRoot,
                    skillDir,
                    name,
                    isGlobalSkillsLinked: false,
                    skillExistsInGlobalFolder: false,
                    fullAliasRoot,
                    userProfileDirectory,
                    out var eval,
                    out var conflictMessage))
            {
                throw new InvalidOperationException(conflictMessage ?? $"Antigravity 配置中技能 {name} 存在冲突，无法安全恢复整目录联接。");
            }

            if (eval.IsExcluded || !eval.IsIncludedByEntry)
            {
                disabledNames.Add(name);
            }
        }

        if (root["entries"] is JsonArray entries)
        {
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (entries[i] is JsonObject entry &&
                    entry.Count == 1 &&
                    TryReadNonEmptyString(entry, "path", out var rawPath) &&
                    TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved) &&
                    (IsDirectChildOf(resolved, fullSkillsRoot) || IsDirectChildOf(resolved, fullAliasRoot)))
                {
                    entries.RemoveAt(i);
                }
            }
        }

        foreach (var name in disabledNames)
        {
            AddToStringArrayProperty(root, "exclude", name);
        }

        CleanupEmptyArrayProperty(root, "exclude");
        CleanupEmptyArrayProperty(root, "entries");

        return Serialize(root, manifestText);
    }

    private static string BuildOverrideNote(bool hasCliOverride, IReadOnlyList<string>? overrideLocations)
    {
        if (overrideLocations is { Count: > 0 })
        {
            return $"（提示：{string.Join("、", overrideLocations)} 中存在同名技能，Antigravity 会独立读取该路径且不受 exclude 或逐技能 entries 控制）";
        }

        return hasCliOverride
            ? "（提示：~/.gemini/skills 或 ~/.gemini/antigravity-cli/skills 中存在同名技能，Antigravity CLI 会优先读取该路径且不受 exclude 隐藏）"
            : string.Empty;
    }

    private static bool IsDirectChildOf(string candidate, string parent)
    {
        var candidateParent = Path.GetDirectoryName(NormalizePath(candidate));
        return candidateParent is not null &&
            string.Equals(NormalizePath(candidateParent), NormalizePath(parent), StringComparison.OrdinalIgnoreCase);
    }

    private static string Serialize(JsonObject root, string? originalText)
    {
        if (root.Count == 0 && string.IsNullOrWhiteSpace(originalText))
        {
            return string.Empty;
        }

        var json = root.ToJsonString(SerializerOptions);
        var newline = originalText?.Contains("\r\n", StringComparison.Ordinal) == true ? "\r\n" : "\n";
        if (newline == "\n")
        {
            json = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        }
        else if (!json.Contains("\r\n", StringComparison.Ordinal))
        {
            json = json.Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        if (originalText is null || originalText.EndsWith('\n') || originalText.EndsWith('\r'))
        {
            json += newline;
        }

        return json;
    }

    private static bool TryParseManifest(string? manifestText, out JsonObject root, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(manifestText))
        {
            root = new JsonObject();
            return true;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(manifestText, documentOptions: StrictDocumentOptions);
        }
        catch (JsonException exception)
        {
            root = new JsonObject();
            error = $"Antigravity skills.json 不是有效的 JSON：{exception.Message}";
            return false;
        }

        if (parsed is not JsonObject obj)
        {
            root = new JsonObject();
            error = "Antigravity skills.json 根节点必须是 JSON 对象。";
            return false;
        }

        if (!ValidateStringArrayProperty(obj, "exclude", out error))
        {
            root = obj;
            return false;
        }

        if (obj.TryGetPropertyValue("inherits", out var inheritsNode) && inheritsNode is not null && inheritsNode is not JsonArray)
        {
            root = obj;
            error = "Antigravity skills.json 中的 inherits 字段必须是数组。";
            return false;
        }

        if (obj.TryGetPropertyValue("entries", out var entriesNode) && entriesNode is not null)
        {
            if (entriesNode is not JsonArray entries)
            {
                root = obj;
                error = "Antigravity skills.json 中的 entries 字段必须是数组。";
                return false;
            }

            foreach (var entryNode in entries)
            {
                if (entryNode is not JsonObject entryObj ||
                    !TryReadNonEmptyString(entryObj, "path", out _) ||
                    !ValidateStringArrayProperty(entryObj, "exclude", out error) ||
                    !ValidateStringArrayProperty(entryObj, "include_only", out error))
                {
                    root = obj;
                    error ??= "Antigravity skills.json 的 entries 项必须是包含有效 path 字符串的对象。";
                    return false;
                }
            }
        }

        root = obj;
        return true;
    }

    private static bool TryEvaluate(
        JsonObject root,
        string geminiConfigDirectory,
        string skillsRootDirectory,
        string skillDirectory,
        string directoryName,
        bool isGlobalSkillsLinked,
        bool skillExistsInGlobalFolder,
        string? geminiSkillsAliasDirectory,
        string? userProfileDirectory,
        out (bool IsExcluded, bool IsIncludedByFolder, bool IsIncludedByEntry) evaluation,
        out string? conflictMessage)
    {
        conflictMessage = null;
        var fullConfigDir = NormalizePath(geminiConfigDirectory);
        var fullSkillsRoot = NormalizePath(skillsRootDirectory);
        var fullSkillDir = NormalizePath(skillDirectory);
        var aliasRoot = string.IsNullOrWhiteSpace(geminiSkillsAliasDirectory) ? null : NormalizePath(geminiSkillsAliasDirectory);
        var aliasSkillDir = aliasRoot is null ? null : NormalizePath(Path.Combine(aliasRoot, directoryName));

        var topExcluded = ContainsString(root["exclude"] as JsonArray, directoryName);
        var includedByFolder = isGlobalSkillsLinked || skillExistsInGlobalFolder;

        var entryIncludes = false;
        var entryExcludes = false;
        var matchingDirectEntries = 0;

        if (root["entries"] is JsonArray entries)
        {
            foreach (var node in entries)
            {
                if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                    continue;
                if (!TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved))
                    continue;

                if (MatchesAnyPath(resolved, fullSkillsRoot, aliasRoot))
                {
                    var excludes = ContainsString(entry["exclude"] as JsonArray, directoryName);
                    var includeOnly = entry["include_only"] as JsonArray;
                    if (excludes && includeOnly is not null && ContainsString(includeOnly, directoryName))
                    {
                        evaluation = default;
                        conflictMessage = "Antigravity skills.json 中同一目录条目的 include_only 与 exclude 同时包含此技能。";
                        return false;
                    }

                    if (excludes)
                    {
                        entryExcludes = true;
                    }
                    else if (includeOnly is null || ContainsString(includeOnly, directoryName))
                    {
                        entryIncludes = true;
                    }
                }
                else if (MatchesAnyPath(resolved, fullSkillDir, aliasSkillDir))
                {
                    matchingDirectEntries++;
                    var excludes = ContainsString(entry["exclude"] as JsonArray, directoryName);
                    var includeOnly = entry["include_only"] as JsonArray;
                    if (excludes)
                    {
                        entryExcludes = true;
                    }
                    else if (includeOnly is null || ContainsString(includeOnly, directoryName))
                    {
                        entryIncludes = true;
                    }
                }
            }
        }

        if (matchingDirectEntries > 1 || (entryIncludes && entryExcludes))
        {
            evaluation = default;
            conflictMessage = "Antigravity skills.json 中存在多个冲突或矛盾的条目指向此技能，请先手动清理。";
            return false;
        }

        evaluation = (topExcluded || entryExcludes, includedByFolder, entryIncludes);
        return true;
    }

    private static bool ValidateStringArrayProperty(JsonObject obj, string propertyName, out string? error)
    {
        error = null;
        if (!obj.TryGetPropertyValue(propertyName, out var node) || node is null)
            return true;
        if (node is not JsonArray array)
        {
            error = $"Antigravity skills.json 中的 {propertyName} 字段必须是字符串数组。";
            return false;
        }

        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out _))
            {
                error = $"Antigravity skills.json 中的 {propertyName} 只能包含字符串元素。";
                return false;
            }
        }

        return true;
    }

    private static bool TryReadNonEmptyString(JsonObject obj, string propertyName, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetPropertyValue(propertyName, out var node) || node is not JsonValue jsonValue)
            return false;
        if (!jsonValue.TryGetValue<string>(out var raw) || string.IsNullOrWhiteSpace(raw))
            return false;
        value = raw;
        return true;
    }

    internal static bool TryResolveEntryPath(
        string baseDirectory,
        string configuredPath,
        string? userProfileDirectory,
        out string normalized)
    {
        normalized = string.Empty;
        var trimmed = configuredPath.Trim();
        try
        {
            string combined;
            if (trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(userProfileDirectory)) return false;
                var home = NormalizePath(userProfileDirectory);
                combined = trimmed.Length == 1 ? home : Path.Combine(home, trimmed[2..]);
            }
            else if (trimmed.StartsWith('~'))
            {
                return false;
            }
            else
            {
                combined = Path.IsPathRooted(trimmed)
                    ? trimmed
                    : Path.Combine(baseDirectory, trimmed);
            }

            normalized = NormalizePath(combined);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool MatchesAnyPath(string candidate, string primary, string? alias) =>
        string.Equals(candidate, primary, StringComparison.OrdinalIgnoreCase) ||
        (alias is not null && string.Equals(candidate, alias, StringComparison.OrdinalIgnoreCase));

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool ContainsString(JsonArray? array, string target)
    {
        if (array is null) return false;
        foreach (var node in array)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text) &&
                string.Equals(text, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonArray EnsureArrayProperty(JsonObject root, string propertyName)
    {
        if (root[propertyName] is JsonArray existing) return existing;
        var created = new JsonArray();
        root[propertyName] = created;
        return created;
    }

    private static void AddToStringArrayProperty(JsonObject root, string propertyName, string value)
    {
        var array = EnsureArrayProperty(root, propertyName);
        if (!ContainsString(array, value))
        {
            array.Add(value);
        }
    }

    private static bool RemoveFromStringArrayProperty(JsonObject obj, string propertyName, string value)
    {
        if (obj[propertyName] is not JsonArray array) return false;
        var removed = false;
        for (var i = array.Count - 1; i >= 0; i--)
        {
            if (array[i] is JsonValue item && item.TryGetValue<string>(out var text) &&
                string.Equals(text, value, StringComparison.OrdinalIgnoreCase))
            {
                array.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    private static void CleanupEmptyArrayProperty(JsonObject obj, string propertyName)
    {
        if (obj[propertyName] is JsonArray array && array.Count == 0)
        {
            obj.Remove(propertyName);
        }
    }

    private static void RemoveSkillFromEntryExcludes(
        JsonObject root,
        string fullConfigDir,
        string fullSkillsRoot,
        string? aliasRoot,
        string fullSkillDir,
        string? aliasSkillDir,
        string directoryName,
        string? userProfileDirectory)
    {
        if (root["entries"] is not JsonArray entries) return;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved))
                continue;
            if (MatchesAnyPath(resolved, fullSkillsRoot, aliasRoot) ||
                MatchesAnyPath(resolved, fullSkillDir, aliasSkillDir))
            {
                RemoveFromStringArrayProperty(entry, "exclude", directoryName);
                CleanupEmptyArrayProperty(entry, "exclude");
            }
        }
    }

    private static bool RemoveSkillFromRootIncludeOnly(
        JsonObject root,
        string fullConfigDir,
        string fullSkillsRoot,
        string? aliasRoot,
        string directoryName,
        string? userProfileDirectory)
    {
        if (root["entries"] is not JsonArray entries) return false;
        var removedAny = false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved) ||
                !MatchesAnyPath(resolved, fullSkillsRoot, aliasRoot))
                continue;
            if (RemoveFromStringArrayProperty(entry, "include_only", directoryName))
            {
                removedAny = true;
            }
        }

        return removedAny;
    }

    private static bool HasUncappedRootEntry(
        JsonObject root,
        string fullConfigDir,
        string fullSkillsRoot,
        string? aliasRoot,
        string directoryName,
        string? userProfileDirectory)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved) ||
                !MatchesAnyPath(resolved, fullSkillsRoot, aliasRoot))
                continue;
            if (entry["include_only"] is null && !ContainsString(entry["exclude"] as JsonArray, directoryName))
                return true;
        }
        return false;
    }

    private static bool HasDirectEntryForSkill(
        JsonObject root,
        string fullConfigDir,
        string fullSkillDir,
        string? aliasSkillDir,
        string directoryName,
        string? userProfileDirectory)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved) ||
                !MatchesAnyPath(resolved, fullSkillDir, aliasSkillDir))
                continue;
            if (entry["include_only"] is not JsonArray includeOnly || ContainsString(includeOnly, directoryName))
                return true;
        }
        return false;
    }

    private static bool HasDirectEntryWithExtraProperties(
        JsonObject root,
        string fullConfigDir,
        string fullSkillDir,
        string? aliasSkillDir,
        string? userProfileDirectory)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || entry.Count <= 1 || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved) &&
                MatchesAnyPath(resolved, fullSkillDir, aliasSkillDir))
                return true;
        }
        return false;
    }

    private static bool TryAppendIncludeToRootIncludeOnly(
        JsonObject root,
        string fullConfigDir,
        string fullSkillsRoot,
        string? aliasRoot,
        string directoryName,
        string? userProfileDirectory)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved) &&
                MatchesAnyPath(resolved, fullSkillsRoot, aliasRoot) &&
                entry["include_only"] is JsonArray includeOnly)
            {
                if (!ContainsString(includeOnly, directoryName))
                {
                    includeOnly.Add(directoryName);
                }
                return true;
            }
        }
        return false;
    }

    private static void RemovePlainDirectEntries(
        JsonObject root,
        string fullConfigDir,
        string fullSkillDir,
        string? aliasSkillDir,
        string? userProfileDirectory)
    {
        if (root["entries"] is not JsonArray entries) return;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i] is JsonObject entry &&
                entry.Count == 1 &&
                TryReadNonEmptyString(entry, "path", out var rawPath) &&
                TryResolveEntryPath(fullConfigDir, rawPath, userProfileDirectory, out var resolved) &&
                MatchesAnyPath(resolved, fullSkillDir, aliasSkillDir))
            {
                entries.RemoveAt(i);
            }
        }
    }
}
