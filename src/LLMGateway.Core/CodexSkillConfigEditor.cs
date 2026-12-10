using System.Text.RegularExpressions;

namespace LLMGateway.Core;

public enum CodexSkillEnablementStatus
{
    Unconfigured,
    Enabled,
    Disabled,
    Conflict,
    InvalidConfiguration,
}

public sealed record CodexSkillEnablement(
    CodexSkillEnablementStatus Status,
    bool? Enabled,
    int MatchingEntries,
    bool UsesUnsupportedDirectorySelector = false);

/// <summary>Edits only the matching [[skills.config]] entry while preserving other TOML text.</summary>
public static class CodexSkillConfigEditor
{
    private static readonly Regex TableHeader = new(@"^\s*\[\[?[^\]]+\]\]?\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SkillTableHeader = new(@"^\s*\[\[\s*skills\s*\.\s*config\s*\]\]\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PathSetting = new(@"^\s*(?<key>path|'path'|""path"")\s*=", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EnabledKey = new(@"^\s*(?:enabled|'enabled'|""enabled"")\s*=", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EnabledSetting = new(@"^\s*(?<key>enabled|'enabled'|""enabled"")\s*=\s*(?<value>true|false)\s*(?:#.*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static CodexSkillEnablement Inspect(string? configText, string skillDirectory)
    {
        var matches = FindMatches(configText ?? string.Empty, skillDirectory, out var invalid);
        if (invalid) return new(CodexSkillEnablementStatus.InvalidConfiguration, null, matches.Count);
        if (matches.Count == 0) return new(CodexSkillEnablementStatus.Unconfigured, true, 0);
        if (matches.Count > 1) return new(CodexSkillEnablementStatus.Conflict, null, matches.Count);
        if (UsesDirectorySelector(matches[0].Lines, skillDirectory))
        {
            return new(CodexSkillEnablementStatus.Enabled, true, 1, UsesUnsupportedDirectorySelector: true);
        }
        var enabledLines = matches[0].Lines.Where(static line => EnabledKey.IsMatch(line)).ToArray();
        if (enabledLines.Length != 1 || !EnabledSetting.IsMatch(enabledLines[0]) ||
            !bool.TryParse(EnabledSetting.Match(enabledLines[0]).Groups["value"].Value, out var enabled))
            return new(CodexSkillEnablementStatus.InvalidConfiguration, null, 1);
        return new(enabled ? CodexSkillEnablementStatus.Enabled : CodexSkillEnablementStatus.Disabled, enabled, 1);
    }

    public static string SetEnabled(string? configText, string skillDirectory, string manifestPath, bool enabled)
    {
        var text = configText ?? string.Empty;
        var matches = FindMatches(text, skillDirectory, out var invalid);
        if (invalid) throw new InvalidOperationException("Codex 的 skills.config 配置无法安全解析；未写入更改。");
        if (matches.Count > 1) throw new InvalidOperationException("Codex 中存在多个指向此技能的配置条目；请先在 Codex 配置中消除重复项。");

        var lines = CodexTomlUtility.Split(text, out var newline, out var finalNewline);
        if (matches.Count == 1)
        {
            var block = matches[0];
            var pathLineIndex = Enumerable.Range(block.Start + 1, block.End - block.Start - 1)
                .Single(index => PathSetting.IsMatch(lines[index]));
            var configuredPath = CodexTomlUtility.ReadTomlStringValue(lines[pathLineIndex], PathSetting, "path")
                ?? throw new InvalidOperationException("Codex 中此技能的 path 字段无法安全解析；未写入更改。");
            if (IsSkillDirectoryPath(configuredPath, skillDirectory))
            {
                lines[pathLineIndex] = ReplaceTomlStringValue(lines[pathLineIndex], Path.GetFullPath(manifestPath));
            }

            var enabledLines = Enumerable.Range(block.Start, block.End - block.Start)
                .Where(index => EnabledKey.IsMatch(lines[index])).ToArray();
            if (enabledLines.Length > 1)
                throw new InvalidOperationException("Codex 中此技能的 enabled 字段重复；未写入更改。");
            if (enabledLines.Length == 1)
            {
                if (!EnabledSetting.IsMatch(lines[enabledLines[0]]))
                    throw new InvalidOperationException("Codex 中此技能的 enabled 字段不是布尔值；未写入更改。");
                var match = EnabledSetting.Match(lines[enabledLines[0]]);
                var value = match.Groups["value"];
                lines[enabledLines[0]] = lines[enabledLines[0]][..value.Index] + enabled.ToString().ToLowerInvariant() +
                    lines[enabledLines[0]][(value.Index + value.Length)..];
            }
            else
            {
                lines.Insert(block.End, "enabled = " + enabled.ToString().ToLowerInvariant());
            }
            return CodexTomlUtility.Join(lines, newline, finalNewline);
        }

        if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1])) lines.Add(string.Empty);
        lines.Add("[[skills.config]]");
        lines.Add("path = " + CodexTomlUtility.QuoteTomlString(Path.GetFullPath(manifestPath)));
        lines.Add("enabled = " + enabled.ToString().ToLowerInvariant());
        return CodexTomlUtility.Join(lines, newline, finalNewline);
    }

    private static List<(int Start, int End, List<string> Lines)> FindMatches(string text, string skillDirectory, out bool invalid)
    {
        invalid = false;
        List<string> lines;
        var blocks = new List<(int Start, int End, List<string> Lines)>();
        try
        {
            lines = CodexTomlUtility.Split(text, out _, out _);
            var multiline = MultilineString.None;
            var arrayDepth = 0;
            var currentSkillStart = -1;
            for (var index = 0; index < lines.Count; index++)
            {
                var line = lines[index];
                var atTableLevel = multiline == MultilineString.None && arrayDepth == 0;
                if (atTableLevel && TableHeader.IsMatch(line))
                {
                    if (currentSkillStart >= 0)
                    {
                        AddSkillBlock(lines, currentSkillStart, index, skillDirectory, blocks, ref invalid);
                        if (invalid) return blocks;
                        currentSkillStart = -1;
                    }
                    if (SkillTableHeader.IsMatch(line)) currentSkillStart = index;
                }
                else if (atTableLevel && line.TrimStart().StartsWith("[", StringComparison.Ordinal))
                {
                    invalid = true;
                    return blocks;
                }
                CodexTomlUtility.ScanTomlLine(line, ref multiline, ref arrayDepth);
            }
            if (currentSkillStart >= 0)
                AddSkillBlock(lines, currentSkillStart, lines.Count, skillDirectory, blocks, ref invalid);
            CodexTomlUtility.EnsureClosedTomlDocument(multiline, arrayDepth);
        }
        catch (InvalidOperationException)
        {
            invalid = true;
            return [];
        }
        return blocks;
    }

    private static void AddSkillBlock(
        IReadOnlyList<string> lines, int start, int end, string skillDirectory,
        List<(int Start, int End, List<string> Lines)> blocks, ref bool invalid)
    {
        var content = lines.Skip(start + 1).Take(end - start - 1).ToList();
        var paths = content.Where(static line => PathSetting.IsMatch(line))
            .Select(static line => CodexTomlUtility.ReadTomlStringValue(line, PathSetting, "path"))
            .ToArray();
        if (paths.Length > 1) { invalid = true; return; }
        if (paths.Length == 1 && paths[0] is { } path && MatchesSkillPath(path, skillDirectory))
            blocks.Add((start, end, content));
    }

    private static bool MatchesSkillPath(string configuredPath, string skillDirectory)
    {
        try
        {
            var configured = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredPath));
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(skillDirectory));
            var manifest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(directory, "SKILL.md")));
            return string.Equals(configured, directory, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(configured, manifest, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsSkillDirectoryPath(string configuredPath, string skillDirectory)
    {
        try
        {
            var configured = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredPath));
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(skillDirectory));
            return string.Equals(configured, directory, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool UsesDirectorySelector(IReadOnlyList<string> lines, string skillDirectory)
    {
        var pathLine = lines.SingleOrDefault(static line => PathSetting.IsMatch(line));
        var configuredPath = pathLine is null
            ? null
            : CodexTomlUtility.ReadTomlStringValue(pathLine, PathSetting, "path");
        return configuredPath is not null && IsSkillDirectoryPath(configuredPath, skillDirectory);
    }

    private static string ReplaceTomlStringValue(string line, string replacement)
    {
        var setting = PathSetting.Match(line);
        var valueStart = setting.Length;
        while (valueStart < line.Length && char.IsWhiteSpace(line[valueStart])) valueStart++;

        var value = line[valueStart..];
        var valueLength = FindTomlStringValueLength(value);
        if (valueLength == 0)
            throw new InvalidOperationException("Codex 中此技能的 path 字段无法安全改写；未写入更改。");

        return line[..valueStart] + CodexTomlUtility.QuoteTomlString(replacement) + line[(valueStart + valueLength)..];
    }

    private static int FindTomlStringValueLength(string value)
    {
        if (value.Length < 2) return 0;
        if (value[0] == '\'')
        {
            var closingQuote = value.IndexOf('\'', 1);
            return closingQuote < 0 ? 0 : closingQuote + 1;
        }
        if (value[0] != '"') return 0;

        for (var index = 1; index < value.Length; index++)
        {
            if (value[index] == '\\')
            {
                index++;
                continue;
            }
            if (value[index] == '"') return index + 1;
        }
        return 0;
    }
}
