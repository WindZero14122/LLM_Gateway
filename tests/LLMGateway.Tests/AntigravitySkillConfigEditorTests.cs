using LLMGateway.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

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
    public void Disabling_a_direct_entry_also_excludes_inherited_skills_and_preserves_other_entries()
    {
        var otherSkillDirectory = Path.Combine(SkillsRoot, "another-skill");
        var original = JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { path = SkillDir },
                new { path = otherSkillDirectory },
            },
            inherits = new[] { new { path = Path.Combine("C:\\team", ".agents", "skills.json") } },
            extensionRule = "keep",
        });

        var disabled = AntigravitySkillConfigEditor.SetEnabled(
            original,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: false);
        var disabledRoot = JsonNode.Parse(disabled)!.AsObject();
        var disabledEntries = disabledRoot["entries"]!.AsArray();

        Assert.Contains("code-review", disabledRoot["exclude"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.DoesNotContain(disabledEntries, node =>
            string.Equals(node!["path"]!.GetValue<string>(), SkillDir, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(disabledEntries, node =>
            string.Equals(node!["path"]!.GetValue<string>(), otherSkillDirectory, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Path.Combine("C:\\team", ".agents", "skills.json"),
            disabledRoot["inherits"]![0]!["path"]!.GetValue<string>());
        Assert.Equal("keep", disabledRoot["extensionRule"]!.GetValue<string>());
        Assert.False(AntigravitySkillConfigEditor.Inspect(
            disabled,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false).Enabled);
        Assert.True(AntigravitySkillConfigEditor.Inspect(
            disabled,
            GeminiConfigDir,
            SkillsRoot,
            otherSkillDirectory,
            "another-skill",
            isGlobalSkillsLinked: false).Enabled);

        var repeatedDisable = AntigravitySkillConfigEditor.SetEnabled(
            disabled,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: false);
        Assert.Equal(disabled, repeatedDisable);

        var enabled = AntigravitySkillConfigEditor.SetEnabled(
            disabled,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: true);
        var enabledRoot = JsonNode.Parse(enabled)!.AsObject();
        var enabledEntries = enabledRoot["entries"]!.AsArray();

        Assert.Null(enabledRoot["exclude"]);
        Assert.Contains(enabledEntries, node =>
            string.Equals(node!["path"]!.GetValue<string>(), SkillDir, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(enabledEntries, node =>
            string.Equals(node!["path"]!.GetValue<string>(), otherSkillDirectory, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("keep", enabledRoot["extensionRule"]!.GetValue<string>());
        Assert.True(AntigravitySkillConfigEditor.Inspect(
            enabled,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false).Enabled);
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
