namespace LLMGateway.Core;

public enum SkillHarnessKind
{
    Codex = 0,
    Antigravity = 1,
    Dsh = 2,
}

public enum HarnessSkillEnablementStatus
{
    Unconfigured = 0,
    Enabled = 1,
    Disabled = 2,
    Shadowed = 3,
    Conflict = 4,
    InvalidConfiguration = 5,
}

public sealed record HarnessSkillEnablement(
    HarnessSkillEnablementStatus Status,
    bool? Enabled,
    bool CanToggle,
    string? Message = null);

public static class HarnessSkillEnablementConverter
{
    public static HarnessSkillEnablement FromCodex(CodexSkillEnablement codex, bool hasConfigSnapshot = true)
    {
        ArgumentNullException.ThrowIfNull(codex);
        if (!hasConfigSnapshot)
        {
            return new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                "无法读取 Codex 配置文件，状态未知。");
        }

        if (codex.UsesUnsupportedDirectorySelector)
        {
            return new(
                HarnessSkillEnablementStatus.Enabled,
                true,
                true,
                "Codex 忽略了旧目录路径配置，此技能当前仍可加载。关闭开关后会规范为 SKILL.md 路径。此开关只控制当前文件，其他路径的同名技能仍可能加载。");
        }

        return codex.Status switch
        {
            CodexSkillEnablementStatus.Enabled => new(
                HarnessSkillEnablementStatus.Enabled,
                true,
                true,
                "已在 Codex 配置中启用；重启 Codex 后生效。此开关只控制当前 SKILL.md 路径，其他路径的同名技能仍可能加载。"),
            CodexSkillEnablementStatus.Disabled => new(
                HarnessSkillEnablementStatus.Disabled,
                false,
                true,
                "已在 Codex 配置中禁用；重启 Codex 后生效。其他路径的同名技能仍可能加载。"),
            CodexSkillEnablementStatus.Unconfigured => new(
                HarnessSkillEnablementStatus.Unconfigured,
                true,
                true,
                "使用 Codex 默认设置（未单独配置）。此开关只控制当前 SKILL.md 路径，其他路径的同名技能仍可能加载。"),
            CodexSkillEnablementStatus.Conflict => new(
                HarnessSkillEnablementStatus.Conflict,
                null,
                false,
                "Codex 配置中有重复条目，请先清理后再开关。"),
            _ => new(
                HarnessSkillEnablementStatus.InvalidConfiguration,
                null,
                false,
                "无法解析 Codex 配置文件，请先检查配置格式。"),
        };
    }
}
