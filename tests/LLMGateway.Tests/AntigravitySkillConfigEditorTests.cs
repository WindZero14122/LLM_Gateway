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

    [Fact]
    public void Unlinked_disable_without_inherits_removes_entry_without_adding_top_level_exclude()
    {
        var otherDir = Path.Combine(SkillsRoot, "other");
        var json = JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { path = SkillDir },
                new { path = otherDir },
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

        var root = JsonNode.Parse(updated)!.AsObject();
        Assert.Null(root["exclude"]);
        var remaining = Assert.Single(root["entries"]!.AsArray());
        Assert.Equal(otherDir, remaining!["path"]!.GetValue<string>());
        Assert.False(AntigravitySkillConfigEditor.Inspect(
            updated,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false).Enabled);
    }

    [Fact]
    public void Tilde_and_alias_paths_are_resolved_and_cleaned_on_disable()
    {
        var profile = Path.Combine(Path.GetTempPath(), "agy-home");
        var configDir = Path.Combine(profile, ".gemini", "config");
        var aliasRoot = Path.Combine(configDir, "skills");
        var agentsRoot = Path.Combine(profile, ".agents", "skills");
        var targetSkill = Path.Combine(agentsRoot, "alpha");
        var aliasSkill = Path.Combine(aliasRoot, "alpha");

        var tildeJson = """{ "entries": [ { "path": "~/.agents/skills/alpha" } ] }""";
        Assert.True(AntigravitySkillConfigEditor.Inspect(
            tildeJson,
            configDir,
            agentsRoot,
            targetSkill,
            "alpha",
            isGlobalSkillsLinked: false,
            userProfileDirectory: profile).Enabled);

        var disabledTilde = AntigravitySkillConfigEditor.SetEnabled(
            tildeJson,
            configDir,
            agentsRoot,
            targetSkill,
            "alpha",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: false,
            userProfileDirectory: profile);
        Assert.Null(JsonNode.Parse(disabledTilde)!.AsObject()["entries"]);

        var aliasJson = JsonSerializer.Serialize(new { entries = new[] { new { path = aliasSkill } } });
        Assert.True(AntigravitySkillConfigEditor.Inspect(
            aliasJson,
            configDir,
            agentsRoot,
            targetSkill,
            "alpha",
            isGlobalSkillsLinked: true,
            geminiSkillsAliasDirectory: aliasRoot,
            userProfileDirectory: profile).Enabled);

        var disabledAlias = AntigravitySkillConfigEditor.SetEnabled(
            aliasJson,
            configDir,
            agentsRoot,
            targetSkill,
            "alpha",
            isGlobalSkillsLinked: true,
            skillExistsInGlobalFolder: false,
            enabled: false,
            geminiSkillsAliasDirectory: aliasRoot,
            userProfileDirectory: profile);
        var disabledAliasRoot = JsonNode.Parse(disabledAlias)!.AsObject();
        Assert.Null(disabledAliasRoot["entries"]);
        Assert.Contains("alpha", disabledAliasRoot["exclude"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void Disabling_skill_in_root_include_only_removes_it_from_include_only()
    {
        var json = JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new { path = SkillsRoot, include_only = new[] { "code-review", "other" } },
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

        var root = JsonNode.Parse(updated)!.AsObject();
        var includeOnly = root["entries"]![0]!["include_only"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "other" }, includeOnly);
        Assert.Contains("code-review", root["exclude"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(AntigravitySkillConfigEditor.Inspect(
            updated,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false).Enabled);

        var reEnabled = AntigravitySkillConfigEditor.SetEnabled(
            updated,
            GeminiConfigDir,
            SkillsRoot,
            SkillDir,
            "code-review",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: true);
        var reEnabledRoot = JsonNode.Parse(reEnabled)!.AsObject();
        Assert.Null(reEnabledRoot["exclude"]);
        Assert.Contains("code-review",
            reEnabledRoot["entries"]![0]!["include_only"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void Migration_and_restore_preserve_external_rules_excludes_and_rewrites_alias_entries()
    {
        var profile = Path.Combine(Path.GetTempPath(), "agy-migrate");
        var configDir = Path.Combine(profile, ".gemini", "config");
        var aliasRoot = Path.Combine(configDir, "skills");
        var agentsRoot = Path.Combine(profile, ".agents", "skills");
        var alpha = Path.Combine(agentsRoot, "alpha");
        var beta = Path.Combine(agentsRoot, "beta");
        var gammaAlias = Path.Combine(aliasRoot, "gamma");
        var gamma = Path.Combine(agentsRoot, "gamma");
        var external = @"E:\Project\Skills\Codex_Subagent";

        var original = JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { path = gammaAlias },
                new { path = external },
            },
            exclude = new[] { "beta", "missing-external" },
            customKey = "keep",
        });

        var migrated = AntigravitySkillConfigEditor.BuildPerSkillMigration(
            original,
            configDir,
            aliasRoot,
            agentsRoot,
            [alpha, beta, gamma],
            profile);

        Assert.Equal([alpha], migrated.AddedEntryPaths);
        Assert.Equal(["beta"], migrated.ExcludedSkills);
        Assert.Equal(["beta"], migrated.RemovedExcludes);

        var migratedRoot = JsonNode.Parse(migrated.UpdatedManifestText)!.AsObject();
        var migratedPaths = migratedRoot["entries"]!.AsArray().Select(n => n!["path"]!.GetValue<string>()).ToArray();
        Assert.Contains(alpha, migratedPaths);
        Assert.Contains(gamma, migratedPaths);
        Assert.Contains(external, migratedPaths);
        Assert.DoesNotContain(beta, migratedPaths);
        Assert.DoesNotContain(gammaAlias, migratedPaths);
        Assert.Equal(["missing-external"], migratedRoot["exclude"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal("keep", migratedRoot["customKey"]!.GetValue<string>());

        // Toggle alpha off after migration, then restore linked directory mode.
        var afterDisableAlpha = AntigravitySkillConfigEditor.SetEnabled(
            migrated.UpdatedManifestText,
            configDir,
            agentsRoot,
            alpha,
            "alpha",
            isGlobalSkillsLinked: false,
            skillExistsInGlobalFolder: false,
            enabled: false,
            userProfileDirectory: profile);

        var restored = AntigravitySkillConfigEditor.BuildRestoreLinkedDirectoryManifest(
            afterDisableAlpha,
            configDir,
            aliasRoot,
            agentsRoot,
            [alpha, beta, gamma],
            profile);

        var restoredRoot = JsonNode.Parse(restored)!.AsObject();
        Assert.Equal([external], restoredRoot["entries"]!.AsArray().Select(n => n!["path"]!.GetValue<string>()).ToArray());
        var restoredExcludes = restoredRoot["exclude"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("alpha", restoredExcludes);
        Assert.Contains("beta", restoredExcludes);
        Assert.Contains("missing-external", restoredExcludes);
        Assert.DoesNotContain("gamma", restoredExcludes);
        Assert.Equal("keep", restoredRoot["customKey"]!.GetValue<string>());
    }
}
