using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexSkillConfigEditorTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "skill tests", "qa");
    private static readonly string Manifest = Path.Combine(Root, "SKILL.md");

    [Fact]
    public void SetEnabled_adds_a_path_scoped_record_and_preserves_existing_text()
    {
        const string config = "model = \"gpt-6\"\r\n\r\n[[skills.config]]\r\npath = 'C:\\\\other\\SKILL.md'\r\nenabled = false\r\n";

        var updated = CodexSkillConfigEditor.SetEnabled(config, Root, Manifest, false);

        Assert.StartsWith("model = \"gpt-6\"\r\n", updated);
        Assert.Contains("path = 'C:\\\\other\\SKILL.md'\r\nenabled = false", updated);
        Assert.Contains("path = \"" + Manifest.Replace("\\", "\\\\", StringComparison.Ordinal) + "\"\r\nenabled = false", updated);
        Assert.Equal(CodexSkillEnablementStatus.Disabled, CodexSkillConfigEditor.Inspect(updated, Root).Status);
    }

    [Theory]
    [InlineData("true", CodexSkillEnablementStatus.Enabled)]
    [InlineData("false", CodexSkillEnablementStatus.Disabled)]
    public void Inspect_reads_existing_directory_or_manifest_paths(string enabled, CodexSkillEnablementStatus expected)
    {
        var config = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Manifest)}\nenabled = {enabled}\n";

        Assert.Equal(expected, CodexSkillConfigEditor.Inspect(config, Root).Status);
    }

    [Fact]
    public void Inspect_treats_unsupported_directory_selector_as_effectively_enabled()
    {
        var config = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Root)}\nenabled = false\n";

        var state = CodexSkillConfigEditor.Inspect(config, Root);

        Assert.Equal(CodexSkillEnablementStatus.Enabled, state.Status);
        Assert.True(state.Enabled);
        Assert.Equal(1, state.MatchingEntries);
        Assert.True(state.UsesUnsupportedDirectorySelector);
    }

    [Fact]
    public void SetEnabled_normalizes_directory_selector_to_manifest_and_preserves_suffix()
    {
        var config = $"model = 'keep'\n\n[[skills.config]]\npath = '{Root}' # legacy location\nenabled = true # user setting\n";

        var disabled = CodexSkillConfigEditor.SetEnabled(config, Root, Manifest, false);

        Assert.Contains("path = " + System.Text.Json.JsonSerializer.Serialize(Manifest) + " # legacy location", disabled);
        Assert.DoesNotContain("path = '" + Root + "'", disabled);
        Assert.Contains("enabled = false # user setting", disabled);
        Assert.Contains("model = 'keep'", disabled);
        var disabledState = CodexSkillConfigEditor.Inspect(disabled, Root);
        Assert.Equal(CodexSkillEnablementStatus.Disabled, disabledState.Status);
        Assert.False(disabledState.Enabled);
        Assert.False(disabledState.UsesUnsupportedDirectorySelector);

        var enabled = CodexSkillConfigEditor.SetEnabled(disabled, Root, Manifest, true);
        Assert.Contains("enabled = true # user setting", enabled);
        Assert.Equal(CodexSkillEnablementStatus.Enabled, CodexSkillConfigEditor.Inspect(enabled, Root).Status);
    }

    [Fact]
    public void SetEnabled_updates_only_the_enabled_value_and_keeps_inline_comment()
    {
        var config = $"model = 'keep'\n\n[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Manifest)}\nenabled = false # owned by user\n";

        var updated = CodexSkillConfigEditor.SetEnabled(config, Root, Manifest, true);

        Assert.Contains("enabled = true # owned by user", updated);
        Assert.Contains("model = 'keep'", updated);
        Assert.Equal(CodexSkillEnablementStatus.Enabled, CodexSkillConfigEditor.Inspect(updated, Root).Status);
    }

    [Fact]
    public void Duplicate_matching_entries_are_reported_and_not_rewritten()
    {
        var table = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Manifest)}\nenabled = true\n";
        var config = table + "\n" + table;

        Assert.Equal(CodexSkillEnablementStatus.Conflict, CodexSkillConfigEditor.Inspect(config, Root).Status);
        Assert.Throws<InvalidOperationException>(() => CodexSkillConfigEditor.SetEnabled(config, Root, Manifest, false));
    }

    [Fact]
    public void Directory_and_manifest_selectors_are_a_conflict_and_are_not_rewritten()
    {
        var directoryRule = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Root)}\nenabled = false\n";
        var manifestRule = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Manifest)}\nenabled = true\n";
        var config = directoryRule + "\n" + manifestRule;

        var state = CodexSkillConfigEditor.Inspect(config, Root);

        Assert.Equal(CodexSkillEnablementStatus.Conflict, state.Status);
        Assert.Null(state.Enabled);
        Assert.False(state.UsesUnsupportedDirectorySelector);
        Assert.Throws<InvalidOperationException>(() => CodexSkillConfigEditor.SetEnabled(config, Root, Manifest, false));
    }

    [Fact]
    public void Duplicate_path_fields_are_reported_as_invalid()
    {
        var config = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Manifest)}\npath = {System.Text.Json.JsonSerializer.Serialize(Root)}\nenabled = true\n";

        Assert.Equal(CodexSkillEnablementStatus.InvalidConfiguration, CodexSkillConfigEditor.Inspect(config, Root).Status);
    }

    [Fact]
    public void SetEnabled_does_not_add_a_second_enabled_key_when_the_existing_value_is_not_boolean()
    {
        var config = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Manifest)}\nenabled = 1\n";

        Assert.Equal(CodexSkillEnablementStatus.InvalidConfiguration, CodexSkillConfigEditor.Inspect(config, Root).Status);
        Assert.Throws<InvalidOperationException>(() => CodexSkillConfigEditor.SetEnabled(config, Root, Manifest, false));
    }

    [Fact]
    public void SetEnabled_ignores_table_shaped_text_inside_multiline_string()
    {
        var fakeTable = $"[[skills.config]]\npath = {System.Text.Json.JsonSerializer.Serialize(Manifest)}";
        var config = $"banner = \"\"\"\n{fakeTable}\n\"\"\"\n";

        Assert.Equal(CodexSkillEnablementStatus.Unconfigured, CodexSkillConfigEditor.Inspect(config, Root).Status);

        var updated = CodexSkillConfigEditor.SetEnabled(config, Root, Manifest, enabled: false);

        Assert.Contains($"banner = \"\"\"\n{fakeTable}\n\"\"\"", updated, StringComparison.Ordinal);
        Assert.Equal(CodexSkillEnablementStatus.Disabled, CodexSkillConfigEditor.Inspect(updated, Root).Status);
    }
}
