using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class AntigravitySkillConfigEditorTests
{
    private static readonly string GeminiConfigDir = Path.Combine(Path.GetTempPath(), "agy-test", ".gemini", "config");
    private static readonly string SkillsRoot = Path.Combine(Path.GetTempPath(), "agy-test", ".agents", "skills");
    private static readonly string SkillDir = Path.Combine(SkillsRoot, "code-review");

    [Fact]
    public void Linked_global_skills_default_enabled_and_disable_via_top_level_exclude()
    {
        var initial = AntigravitySkillConfigEditor.Inspect(
            null,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: true);

        Assert.Equal(HarnessSkillEnablementStatus.Unconfigured, initial.Status);
        Assert.True(initial.Enabled);
        Assert.True(initial.CanToggle);

        const string existing = "{\n  \"entries\": [\n    { \"path\": \"C:\\\\custom\\\\skills\" }\n  ],\n  \"inherits\": [\n    { \"path\": \"C:\\\\team\\\\skills.json\" }\n  ]\n}\n";
        var disabled = AntigravitySkillConfigEditor.SetEnabled(
            existing,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: true,
            skillExistsInGlobalFolder: false,
            enabled: false);

        Assert.Contains("\"inherits\"", disabled, StringComparison.Ordinal);
        Assert.Contains("\"C:\\\\custom\\\\skills\"", disabled, StringComparison.Ordinal);
        Assert.Contains("\"exclude\"", disabled, StringComparison.Ordinal);

        var inspectedDisabled = AntigravitySkillConfigEditor.Inspect(
            disabled,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: true);
        Assert.Equal(HarnessSkillEnablementStatus.Disabled, inspectedDisabled.Status);
        Assert.False(inspectedDisabled.Enabled);

        var reEnabled = AntigravitySkillConfigEditor.SetEnabled(
            disabled,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: true,
            skillExistsInGlobalFolder: false,
            enabled: true);

        Assert.DoesNotContain("\"exclude\"", reEnabled, StringComparison.Ordinal);
        Assert.Contains("\"inherits\"", reEnabled, StringComparison.Ordinal);
    }

    [Fact]
    public void Unlinked_skills_default_disabled_and_enable_via_path_entry()
    {
        var initial = AntigravitySkillConfigEditor.Inspect(
            null,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false);

        Assert.Equal(HarnessSkillEnablementStatus.Unconfigured, initial.Status);
        Assert.False(initial.Enabled);
        Assert.True(initial.CanToggle);

        var enabledJson = AntigravitySkillConfigEditor.SetEnabled(
            null,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: true);

        var inspectedEnabled = AntigravitySkillConfigEditor.Inspect(
            enabledJson,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false);
        Assert.Equal(HarnessSkillEnablementStatus.Enabled, inspectedEnabled.Status);
        Assert.True(inspectedEnabled.Enabled);

        var disabledJson = AntigravitySkillConfigEditor.SetEnabled(
            enabledJson,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: false);

        var inspectedDisabled = AntigravitySkillConfigEditor.Inspect(
            disabledJson,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false);
        Assert.False(inspectedDisabled.Enabled);
    }

    [Fact]
    public void Invalid_json_and_conflicting_entries_fail_closed()
    {
        var invalid = AntigravitySkillConfigEditor.Inspect(
            "{ invalid",
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: true);

        Assert.Equal(HarnessSkillEnablementStatus.InvalidConfiguration, invalid.Status);
        Assert.False(invalid.CanToggle);
        Assert.Throws<InvalidOperationException>(() => AntigravitySkillConfigEditor.SetEnabled(
            "{ invalid",
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            true,
            false,
            false));

        var duplicateEntry = System.Text.Json.JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { path = SkillDir },
                new { path = Path.Combine("..", "..", ".agents", "skills", "code-review") },
            },
        });
        var conflict = AntigravitySkillConfigEditor.Inspect(
            duplicateEntry,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false);

        Assert.Equal(HarnessSkillEnablementStatus.Conflict, conflict.Status);
        Assert.False(conflict.CanToggle);
    }

    [Fact]
    public void Custom_entry_with_extra_properties_is_preserved_when_disabled()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { path = SkillDir, customNote = "keep-me" },
            },
        });

        var updated = AntigravitySkillConfigEditor.SetEnabled(
            json,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: false);

        Assert.Contains("\"customNote\": \"keep-me\"", updated, StringComparison.Ordinal);
        Assert.Contains("\"exclude\"", updated, StringComparison.Ordinal);
        Assert.False(AntigravitySkillConfigEditor.Inspect(
            updated,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false).Enabled);
    }
}
