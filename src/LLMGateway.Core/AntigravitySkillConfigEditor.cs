using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Core;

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
        bool hasCliOverride = false)
    {
        if (!TryParseManifest(manifestText, out var root, out var parseError))
        {
            return new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                parseError ?? "无法解析 Antigravity 的 skills.json 配置，未写入更改。");
        }

        if (!TryEvaluate(
                root,
                geminiConfigDirectory,
                skillsRootDirectory,
                skillDirectory,
                directoryName,
                isGlobalSkillsLinked,
                skillExistsInGlobalFolder,
                out var evaluation,
                out var conflictMessage))
        {
            return new(
                HarnessSkillEnablementStatus.Conflict,
                null,
                false,
                conflictMessage);
        }

        var cliNote = hasCliOverride
            ? "（提示：~/.gemini/skills 或 ~/.gemini/antigravity-cli/skills 中存在同名技能，Antigravity CLI 会优先读取该路径且不受 exclude 隐藏）"
            : string.Empty;

        if (evaluation.IsExcluded)
        {
            return new(
                HarnessSkillEnablementStatus.Disabled,
                false,
                true,
                "已通过 Antigravity skills.json 的 exclude 隐藏。" + cliNote);
        }

        if (evaluation.IsIncludedByFolder || evaluation.IsIncludedByEntry)
        {
            var status = evaluation.IsIncludedByEntry
                ? HarnessSkillEnablementStatus.Enabled
                : HarnessSkillEnablementStatus.Unconfigured;
            var reason = isGlobalSkillsLinked
                ? (evaluation.IsIncludedByEntry
                    ? "已在 Antigravity 配置中启用（共享 ~/.agents/skills）。"
                    : "使用 Antigravity 默认设置（~/.gemini/config/skills 已关联 ~/.agents/skills）。")
                : (skillExistsInGlobalFolder
                    ? "在 Antigravity 全局技能目录中启用。"
                    : "已通过 skills.json 的 entries 按路径启用。");
            return new(status, true, true, reason + cliNote);
        }

        return new(
            HarnessSkillEnablementStatus.Unconfigured,
            false,
            true,
            "未加入 Antigravity（~/.gemini/config/skills 未关联 ~/.agents/skills）；开启后将按路径写入 entries。" + cliNote);
    }

    public static string SetEnabled(
        string? manifestText,
        string geminiConfigDirectory,
        string skillsRootDirectory,
        string skillDirectory,
        string directoryName,
        bool isGlobalSkillsLinked,
        bool skillExistsInGlobalFolder,
        bool enabled)
    {
        if (!TryParseManifest(manifestText, out var root, out var parseError))
        {
            throw new InvalidOperationException(parseError ?? "Antigravity 的 skills.json 格式无效，未写入更改。");
        }

        if (!TryEvaluate(
                root,
                geminiConfigDirectory,
                skillsRootDirectory,
                skillDirectory,
                directoryName,
                isGlobalSkillsLinked,
                skillExistsInGlobalFolder,
                out var evaluation,
                out var conflictMessage))
        {
            throw new InvalidOperationException(conflictMessage ?? "Antigravity 的 skills.json 配置存在冲突，请先手动检查。");
        }

        var fullSkillDirectory = NormalizePath(skillDirectory);
        var fullSkillsRoot = NormalizePath(skillsRootDirectory);
        var fullConfigDir = NormalizePath(geminiConfigDirectory);

        if (enabled)
        {
            RemoveFromStringArrayProperty(root, "exclude", directoryName);
            RemoveSkillFromEntryExcludes(root, fullConfigDir, fullSkillsRoot, fullSkillDirectory, directoryName);

            var nowCoveredByRootOrFolder = isGlobalSkillsLinked ||
                skillExistsInGlobalFolder ||
                HasUncappedRootEntry(root, fullConfigDir, fullSkillsRoot, directoryName);
            var nowCoveredByDirect = HasDirectEntryForSkill(root, fullConfigDir, fullSkillDirectory, directoryName);

            if (!nowCoveredByRootOrFolder && !nowCoveredByDirect)
            {
                if (!TryAppendIncludeToRootIncludeOnly(root, fullConfigDir, fullSkillsRoot, directoryName))
                {
                    var entries = EnsureArrayProperty(root, "entries");
                    entries.Add(new JsonObject { ["path"] = Path.GetFullPath(skillDirectory) });
                }
            }
        }
        else
        {
            var mustUseExclude = isGlobalSkillsLinked ||
                skillExistsInGlobalFolder ||
                HasUncappedRootEntry(root, fullConfigDir, fullSkillsRoot, directoryName) ||
                HasRootIncludeOnlyContaining(root, fullConfigDir, fullSkillsRoot, directoryName) ||
                HasDirectEntryWithExtraProperties(root, fullConfigDir, fullSkillDirectory);

            RemovePlainDirectEntries(root, fullConfigDir, fullSkillDirectory);

            if (mustUseExclude)
            {
                AddToStringArrayProperty(root, "exclude", directoryName);
            }
            else
            {
                RemoveFromStringArrayProperty(root, "exclude", directoryName);
            }
        }

        CleanupEmptyArrayProperty(root, "exclude");
        CleanupEmptyArrayProperty(root, "entries");

        return Serialize(root, manifestText);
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
        out (bool IsExcluded, bool IsIncludedByFolder, bool IsIncludedByEntry) evaluation,
        out string? conflictMessage)
    {
        conflictMessage = null;
        var fullConfigDir = NormalizePath(geminiConfigDirectory);
        var fullSkillsRoot = NormalizePath(skillsRootDirectory);
        var fullSkillDir = NormalizePath(skillDirectory);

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
                if (!TryResolveEntryPath(fullConfigDir, rawPath, out var resolved))
                    continue;

                if (string.Equals(resolved, fullSkillsRoot, StringComparison.OrdinalIgnoreCase))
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
                else if (string.Equals(resolved, fullSkillDir, StringComparison.OrdinalIgnoreCase))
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

    private static bool TryResolveEntryPath(string baseDirectory, string configuredPath, out string normalized)
    {
        normalized = string.Empty;
        var trimmed = configuredPath.Trim();
        if (trimmed.StartsWith('~')) return false;
        try
        {
            var combined = Path.IsPathRooted(trimmed)
                ? trimmed
                : Path.Combine(baseDirectory, trimmed);
            normalized = NormalizePath(combined);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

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

    private static void RemoveFromStringArrayProperty(JsonObject obj, string propertyName, string value)
    {
        if (obj[propertyName] is not JsonArray array) return;
        for (var i = array.Count - 1; i >= 0; i--)
        {
            if (array[i] is JsonValue item && item.TryGetValue<string>(out var text) &&
                string.Equals(text, value, StringComparison.OrdinalIgnoreCase))
            {
                array.RemoveAt(i);
            }
        }
    }

    private static void CleanupEmptyArrayProperty(JsonObject obj, string propertyName)
    {
        if (obj[propertyName] is JsonArray array && array.Count == 0)
        {
            obj.Remove(propertyName);
        }
    }

    private static void RemoveSkillFromEntryExcludes(
        JsonObject root, string fullConfigDir, string fullSkillsRoot, string fullSkillDir, string directoryName)
    {
        if (root["entries"] is not JsonArray entries) return;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, out var resolved))
                continue;
            if (string.Equals(resolved, fullSkillsRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(resolved, fullSkillDir, StringComparison.OrdinalIgnoreCase))
            {
                RemoveFromStringArrayProperty(entry, "exclude", directoryName);
                CleanupEmptyArrayProperty(entry, "exclude");
            }
        }
    }

    private static bool HasUncappedRootEntry(JsonObject root, string fullConfigDir, string fullSkillsRoot, string directoryName)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, out var resolved) ||
                !string.Equals(resolved, fullSkillsRoot, StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry["include_only"] is null && !ContainsString(entry["exclude"] as JsonArray, directoryName))
                return true;
        }
        return false;
    }

    private static bool HasRootIncludeOnlyContaining(JsonObject root, string fullConfigDir, string fullSkillsRoot, string directoryName)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, out var resolved) ||
                !string.Equals(resolved, fullSkillsRoot, StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry["include_only"] is JsonArray includeOnly && ContainsString(includeOnly, directoryName))
                return true;
        }
        return false;
    }

    private static bool HasDirectEntryForSkill(JsonObject root, string fullConfigDir, string fullSkillDir, string directoryName)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (!TryResolveEntryPath(fullConfigDir, rawPath, out var resolved) ||
                !string.Equals(resolved, fullSkillDir, StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry["include_only"] is not JsonArray includeOnly || ContainsString(includeOnly, directoryName))
                return true;
        }
        return false;
    }

    private static bool HasDirectEntryWithExtraProperties(JsonObject root, string fullConfigDir, string fullSkillDir)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (TryResolveEntryPath(fullConfigDir, rawPath, out var resolved) &&
                string.Equals(resolved, fullSkillDir, StringComparison.OrdinalIgnoreCase) &&
                entry.Count > 1)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryAppendIncludeToRootIncludeOnly(JsonObject root, string fullConfigDir, string fullSkillsRoot, string directoryName)
    {
        if (root["entries"] is not JsonArray entries) return false;
        foreach (var node in entries)
        {
            if (node is not JsonObject entry || !TryReadNonEmptyString(entry, "path", out var rawPath))
                continue;
            if (TryResolveEntryPath(fullConfigDir, rawPath, out var resolved) &&
                string.Equals(resolved, fullSkillsRoot, StringComparison.OrdinalIgnoreCase) &&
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

    private static void RemovePlainDirectEntries(JsonObject root, string fullConfigDir, string fullSkillDir)
    {
        if (root["entries"] is not JsonArray entries) return;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i] is JsonObject entry &&
                entry.Count == 1 &&
                TryReadNonEmptyString(entry, "path", out var rawPath) &&
                TryResolveEntryPath(fullConfigDir, rawPath, out var resolved) &&
                string.Equals(resolved, fullSkillDir, StringComparison.OrdinalIgnoreCase))
            {
                entries.RemoveAt(i);
            }
        }
    }
}
