using LLMGateway.App;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class SkillPagePresentationTests
{
    private static readonly HarnessSkillEnablement DefaultOn =
        new(HarnessSkillEnablementStatus.Unconfigured, true, true, "Default enabled");

    private static readonly HarnessSkillEnablement ExplicitOff =
        new(HarnessSkillEnablementStatus.Disabled, false, true, "Explicitly disabled");

    private static SkillListItem MakeSkill(
        string directoryName,
        string? name = null,
        string? description = "Description",
        string? error = null,
        bool directoryMatches = true,
        CodexSkillEnablementStatus codexStatus = CodexSkillEnablementStatus.Unconfigured,
        bool? codexEnabled = true,
        HarnessSkillEnablement? antigravity = null,
        HarnessSkillEnablement? dsh = null,
        string? version = null) =>
        new(
            directoryName,
            Path.Combine("C:\\Users\\demo\\.agents\\skills", directoryName),
            name ?? directoryName,
            null,
            description,
            error,
            error is null ? "HASH" : string.Empty,
            false,
            directoryMatches,
            codexStatus,
            codexEnabled,
            antigravity ?? DefaultOn,
            dsh ?? DefaultOn,
            version);

    [Theory]
    [InlineData("code-review", true)]
    [InlineData("skill1", true)]
    [InlineData("Code-Review", false)]
    [InlineData("-leading", false)]
    [InlineData("trailing-", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void IsValidSkillSlug_checks_skill_naming_rules(string input, bool expected)
    {
        Assert.Equal(expected, SkillPagePresentation.IsValidSkillSlug(input));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("1.2.3", "v1.2.3")]
    [InlineData("v1.2.3", "v1.2.3")]
    [InlineData("V2.0", "V2.0")]
    public void FormatVersionBadge_normalizes_prefix(string? input, string? expected)
    {
        Assert.Equal(expected, SkillPagePresentation.FormatVersionBadge(input));
    }

    [Fact]
    public void CountFilters_and_FilterSkills_separate_buckets_and_match_queries()
    {
        var alpha = MakeSkill("alpha", description: "Code reviewer", codexStatus: CodexSkillEnablementStatus.Enabled, codexEnabled: true);
        var beta = MakeSkill("beta", description: "Disabled helper", codexStatus: CodexSkillEnablementStatus.Disabled, codexEnabled: false);
        var gamma = MakeSkill("gamma", description: "Default enabled", codexStatus: CodexSkillEnablementStatus.Unconfigured, codexEnabled: true);
        var mismatch = MakeSkill("old-dir", name: "new-name", directoryMatches: false, codexStatus: CodexSkillEnablementStatus.Enabled, codexEnabled: true);
        var broken = new SkillListItem(
            "broken",
            "C:\\Users\\demo\\.agents\\skills\\broken",
            null,
            null,
            null,
            "Missing SKILL.md",
            string.Empty,
            false,
            false,
            CodexSkillEnablementStatus.Unconfigured,
            null,
            DefaultOn,
            DefaultOn);
        var items = new[] { alpha, beta, gamma, mismatch, broken };

        var counts = SkillPagePresentation.CountFilters(items);

        Assert.Equal(5, counts.All);
        Assert.Equal(3, counts.Enabled);
        Assert.Equal(1, counts.Disabled);
        Assert.Equal(2, counts.Attention);

        Assert.Equal(new[] { beta }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Disabled, null));
        Assert.Equal(new[] { mismatch, broken }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Attention, null));
        Assert.Equal(new[] { alpha }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.All, "reviewer"));
        Assert.Equal(new[] { broken }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Attention, "missing"));
    }

    [Fact]
    public void FilterSkills_supports_independent_harness_scopes()
    {
        var allOn = MakeSkill("all-on", codexStatus: CodexSkillEnablementStatus.Enabled, codexEnabled: true);
        var agyOnlyOff = MakeSkill("agy-off", antigravity: ExplicitOff);
        var dshOnlyOff = MakeSkill("dsh-off", dsh: ExplicitOff);
        var dshShadowed = MakeSkill("dsh-shadowed", dsh: new HarnessSkillEnablement(HarnessSkillEnablementStatus.Shadowed, null, false, "Shadowed"));
        var items = new[] { allOn, agyOnlyOff, dshOnlyOff, dshShadowed };

        Assert.Equal(new[] { allOn }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Enabled, SkillHarnessFilterKind.All, null));
        Assert.Equal(new[] { agyOnlyOff, dshOnlyOff }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Disabled, SkillHarnessFilterKind.All, null));
        Assert.Equal(new[] { dshShadowed }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Attention, SkillHarnessFilterKind.All, null));

        var agyCounts = SkillPagePresentation.CountFilters(items, SkillHarnessFilterKind.Antigravity);
        Assert.Equal(3, agyCounts.Enabled);
        Assert.Equal(1, agyCounts.Disabled);
        Assert.Equal(0, agyCounts.Attention);
        Assert.Equal(new[] { agyOnlyOff }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Disabled, SkillHarnessFilterKind.Antigravity, null));

        var dshCounts = SkillPagePresentation.CountFilters(items, SkillHarnessFilterKind.Dsh);
        Assert.Equal(2, dshCounts.Enabled);
        Assert.Equal(1, dshCounts.Disabled);
        Assert.Equal(1, dshCounts.Attention);
        Assert.Equal(new[] { dshOnlyOff }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Disabled, SkillHarnessFilterKind.Dsh, null));
        Assert.Equal(new[] { dshShadowed }, SkillPagePresentation.FilterSkills(items, SkillFilterKind.Attention, SkillHarnessFilterKind.Dsh, null));
    }

    [Fact]
    public void Codex_unsupported_directory_rule_reports_the_skill_as_enabled_and_explains_scope()
    {
        var state = HarnessSkillEnablementConverter.FromCodex(new(
            CodexSkillEnablementStatus.Enabled,
            true,
            1,
            UsesUnsupportedDirectorySelector: true));

        Assert.Equal(HarnessSkillEnablementStatus.Enabled, state.Status);
        Assert.True(state.Enabled);
        Assert.True(state.CanToggle);
        Assert.Contains("忽略了旧目录路径", state.Message, StringComparison.Ordinal);
        Assert.Contains("SKILL.md 路径", state.Message, StringComparison.Ordinal);
        Assert.Contains("同名技能仍可能加载", state.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ClassifyStatus_prioritizes_errors_then_warnings_then_multi_harness_enablement()
    {
        var errorItem = new SkillListItem(
            "broken",
            "C:\\broken",
            null,
            null,
            null,
            "Broken",
            string.Empty,
            false,
            false,
            CodexSkillEnablementStatus.Enabled,
            true,
            DefaultOn,
            DefaultOn);
        var codexConflictItem = MakeSkill("conflict", codexStatus: CodexSkillEnablementStatus.Conflict, codexEnabled: null);
        var dshShadowedItem = MakeSkill("shadow", dsh: new HarnessSkillEnablement(HarnessSkillEnablementStatus.Shadowed, null, false, "Shadowed"));
        var mismatchItem = MakeSkill("old", name: "new", directoryMatches: false, codexStatus: CodexSkillEnablementStatus.Enabled, codexEnabled: true);
        var allEnabledItem = MakeSkill("ok", codexStatus: CodexSkillEnablementStatus.Enabled, codexEnabled: true);
        var partialItem = MakeSkill("partial", codexStatus: CodexSkillEnablementStatus.Disabled, codexEnabled: false);
        var allDisabledItem = MakeSkill(
            "off",
            codexStatus: CodexSkillEnablementStatus.Disabled,
            codexEnabled: false,
            antigravity: ExplicitOff,
            dsh: ExplicitOff);

        Assert.Equal(SkillStatusKind.Error, SkillPagePresentation.ClassifyStatus(errorItem));
        Assert.Equal(SkillStatusKind.Warning, SkillPagePresentation.ClassifyStatus(codexConflictItem));
        Assert.Equal(SkillStatusKind.Warning, SkillPagePresentation.ClassifyStatus(dshShadowedItem));
        Assert.Equal(SkillStatusKind.Warning, SkillPagePresentation.ClassifyStatus(mismatchItem));
        Assert.Equal(SkillStatusKind.Enabled, SkillPagePresentation.ClassifyStatus(allEnabledItem));
        Assert.Equal("3/3 已启用", allEnabledItem.ShortStatusBadge);
        Assert.Equal(SkillStatusKind.Partial, SkillPagePresentation.ClassifyStatus(partialItem));
        Assert.Equal("2/3 已启用", partialItem.ShortStatusBadge);
        Assert.Equal(SkillStatusKind.Disabled, SkillPagePresentation.ClassifyStatus(allDisabledItem));
        Assert.Equal("全部已禁用", allDisabledItem.ShortStatusBadge);
    }

    [Theory]
    [InlineData(520, 1)]
    [InlineData(580, 2)]
    [InlineData(718, 2)]
    [InlineData(920, 3)]
    [InlineData(1360, 4)]
    public void CalculateGridColumns_switches_at_responsive_breakpoints(double width, int expectedColumns)
    {
        Assert.Equal(expectedColumns, SkillPagePresentation.CalculateGridColumns(width));
        var slotWidth = SkillPagePresentation.CalculateGridSlotWidth(width);
        Assert.True(slotWidth >= 220);
        Assert.True(expectedColumns * slotWidth <= width - 18);
    }

    [Fact]
    public void BuildResourceRows_pins_manifest_first_and_marks_directories_non_selectable()
    {
        var entries = new SkillFileEntry[]
        {
            new("guide.txt", "guide.txt", false, 128),
            new("references", "references", true, null),
            new("references\\notes.md", "notes.md", false, 2048),
            new("SKILL.md", "SKILL.md", false, 512),
            new("scripts", "scripts", true, null),
            new("scripts\\run.ps1", "run.ps1", false, 64),
        };

        var rows = SkillPagePresentation.BuildResourceRows(entries);

        Assert.Equal(6, rows.Count);
        Assert.True(rows[0].IsManifest);
        Assert.True(rows[0].IsSelectable);
        Assert.Equal("SKILL.md", rows[0].RelativePath);

        Assert.Equal("guide.txt", rows[1].RelativePath);
        Assert.True(rows[1].IsSelectable);
        Assert.Equal("128 B", rows[1].SizeText);

        Assert.Equal("references", rows[2].RelativePath);
        Assert.True(rows[2].IsDirectory);
        Assert.False(rows[2].IsSelectable);

        Assert.Equal("references\\notes.md", rows[3].RelativePath);
        Assert.Equal(1, rows[3].Depth);
        Assert.True(rows[3].IsSelectable);
        Assert.Equal("2 KB", rows[3].SizeText);

        Assert.Equal("scripts", rows[4].RelativePath);
        Assert.False(rows[4].IsSelectable);

        Assert.Equal("scripts\\run.ps1", rows[5].RelativePath);
        Assert.Equal(1, rows[5].Depth);
        Assert.True(rows[5].IsSelectable);
    }
}
