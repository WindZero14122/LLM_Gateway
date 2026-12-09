using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLMGateway.Core;

public sealed record DshSkillDirectoryEntry(
    string EntryName,
    string FullPath,
    bool IsDirectory,
    bool IsReparsePoint,
    string? SkillName,
    bool IsManagedStub,
    bool IsCleanStubDirectory,
    string? Error = null);

public sealed record DshSkillRootSnapshot(
    string DshSkillsPath,
    string Hash,
    bool IsAvailable,
    string? Error,
    IReadOnlyList<DshSkillDirectoryEntry> Entries,
    string? AgentsHomeMismatch = null);

/// <summary>
/// Evaluates DSH Rank-400 (%DSH_HOME%/skills) shadow entries and builds verified disable stubs.
/// </summary>
public static partial class DshSkillConfigEditor
{
    public const string ManagedByValue = "llm-gateway";
    public const string ManagedModeValue = "dsh-disabled-stub";
    private const string UserScopeNote = "作用范围：DSH 用户级共享技能。工作区 .dsh/skills、.agents/skills 或自定义技能目录中的同名技能仍可能被发现。";

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex KebabSkillNamePattern();

    public static bool IsValidDshSkillName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && KebabSkillNamePattern().IsMatch(name.Trim());

    public static HarnessSkillEnablement Inspect(
        DshSkillRootSnapshot? snapshot,
        string? skillName,
        string directoryName,
        bool skillIsValid)
    {
        if (snapshot is null || !snapshot.IsAvailable)
        {
            return new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                WithUserScope(snapshot?.Error ?? "无法读取 DSH 技能目录，开关状态未知。"));
        }

        if (!string.IsNullOrWhiteSpace(snapshot.AgentsHomeMismatch))
        {
            return new(
                HarnessSkillEnablementStatus.Conflict,
                null,
                false,
                WithUserScope($"环境变量 DSH_AGENTS_HOME 已设为“{snapshot.AgentsHomeMismatch}”，DSH 当前不会从此用户级共享目录加载技能。"));
        }

        if (!skillIsValid || !IsValidDshSkillName(skillName))
        {
            return new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                WithUserScope("技能缺少有效 kebab-case name，DSH 不会加载此技能。"));
        }

        var normalizedName = skillName!.Trim();
        var matchingByName = snapshot.Entries
            .Where(entry => string.Equals(entry.SkillName, normalizedName, StringComparison.Ordinal))
            .ToArray();

        var unmanaged = matchingByName.Where(static entry => !entry.IsManagedStub).ToArray();
        var managed = matchingByName.Where(static entry => entry.IsManagedStub).ToArray();

        var occupyingFolder = snapshot.Entries.FirstOrDefault(entry =>
            entry.IsDirectory &&
            string.Equals(entry.EntryName, normalizedName, StringComparison.OrdinalIgnoreCase) &&
            !(entry.IsManagedStub && entry.IsCleanStubDirectory));

        if (unmanaged.Length > 0 || occupyingFolder is not null)
        {
            return new(
                HarnessSkillEnablementStatus.Shadowed,
                null,
                false,
                WithUserScope("DSH 用户级技能目录中存在同名非托管技能或文件夹，为保护用户文件，开关不可用。"));
        }

        if (managed.Length > 1)
        {
            return new(
                HarnessSkillEnablementStatus.Conflict,
                null,
                false,
                WithUserScope("DSH 用户级技能目录中存在多个重复的网关禁用占位目录，请先手动清理。"));
        }

        if (managed.Length == 1)
        {
            if (!managed[0].IsCleanStubDirectory)
            {
                return new(
                    HarnessSkillEnablementStatus.Shadowed,
                    null,
                    false,
                    WithUserScope($"DSH 用户级禁用占位目录 {managed[0].EntryName} 内包含额外文件，已保护并暂停自动开关。"));
            }

            return new(
                HarnessSkillEnablementStatus.Disabled,
                false,
                true,
                WithUserScope("已通过 DSH 用户级技能目录的托管禁用占位屏蔽。"));
        }

        return new(
            HarnessSkillEnablementStatus.Unconfigured,
            true,
            true,
            WithUserScope("已在 DSH 用户级共享技能目录启用（自动从 ~/.agents/skills 加载）。"));
    }

    private static string WithUserScope(string message) => $"{message} {UserScopeNote}";

    public static bool TryParseManagedStub(
        string manifestText,
        out string? skillName,
        out bool isManagedStub)
    {
        skillName = null;
        isManagedStub = false;
        if (string.IsNullOrEmpty(manifestText)) return false;

        var (frontMatter, _, _) = SkillManifestParser.ExtractFrontMatterAndBody(manifestText);
        if (frontMatter is null) return false;

        skillName = ReadScalar(frontMatter, "name");
        var disableModel = ReadBooleanScalar(frontMatter, "disable-model-invocation");
        var userInvocable = ReadBooleanScalar(frontMatter, "user-invocable");

        var (managedBy, mode) = ReadStubMetadata(frontMatter);
        isManagedStub =
            IsValidDshSkillName(skillName) &&
            disableModel == true &&
            userInvocable == false &&
            string.Equals(managedBy, ManagedByValue, StringComparison.Ordinal) &&
            string.Equals(mode, ManagedModeValue, StringComparison.Ordinal);

        return !string.IsNullOrWhiteSpace(skillName);
    }

    public static string BuildDisableStubManifest(string skillName, string sourceSkillDirectory)
    {
        if (!IsValidDshSkillName(skillName))
        {
            throw new ArgumentException("DSH 技能名必须是有效的小写 kebab-case 标识。", nameof(skillName));
        }

        var normalizedName = skillName.Trim();
        var serializedSource = JsonSerializer.Serialize(Path.GetFullPath(sourceSkillDirectory));
        return string.Join(
            "\n",
            "---",
            $"name: {normalizedName}",
            "description: Disabled by LLM Gateway for DSH.",
            "disable-model-invocation: true",
            "user-invocable: false",
            "metadata:",
            $"  managed-by: {ManagedByValue}",
            $"  mode: {ManagedModeValue}",
            $"  source-dir: {serializedSource}",
            "---",
            "# Managed by LLM Gateway (DSH skill disable stub)",
            string.Empty);
    }

    private static string? ReadScalar(string frontMatter, string key) =>
        SkillManifestParser.ReadOptionalDisplayValue(frontMatter, key);

    private static bool? ReadBooleanScalar(string frontMatter, string key)
    {
        var raw = ReadScalar(frontMatter, key);
        if (raw is null) return null;
        return raw.ToLowerInvariant() switch
        {
            "true" or "yes" or "on" or "1" => true,
            "false" or "no" or "off" or "0" => false,
            _ => null,
        };
    }

    private static (string? ManagedBy, string? Mode) ReadStubMetadata(string frontMatter)
    {
        string? managedBy = null;
        string? mode = null;
        var inMetadata = false;
        var metadataIndent = 0;

        foreach (var rawLine in frontMatter.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(rawLine) || rawLine.TrimStart().StartsWith('#'))
                continue;

            var indent = 0;
            while (indent < rawLine.Length && rawLine[indent] == ' ') indent++;
            var trimmed = rawLine.Trim();

            if (indent == 0)
            {
                inMetadata = string.Equals(trimmed, "metadata:", StringComparison.OrdinalIgnoreCase);
                metadataIndent = 0;
                continue;
            }

            if (!inMetadata) continue;
            if (metadataIndent == 0) metadataIndent = indent;
            if (indent < metadataIndent)
            {
                inMetadata = false;
                continue;
            }

            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim();
            var value = Unquote(trimmed[(colon + 1)..].Trim());
            if (string.Equals(key, "managed-by", StringComparison.OrdinalIgnoreCase)) managedBy = value;
            else if (string.Equals(key, "mode", StringComparison.OrdinalIgnoreCase)) mode = value;
        }

        return (managedBy, mode);
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }
        return value;
    }
}
