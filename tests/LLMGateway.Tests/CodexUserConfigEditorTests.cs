using LLMGateway.Core;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Tests;

public sealed class CodexUserConfigEditorTests
{
    [Fact]
    public void Apply_places_managed_root_settings_before_first_table_and_preserves_other_text()
    {
        const string original = "# user's header\nmodel = \"gpt-6-luna\"\n\n[features]\nweb_search = true\n";

        var edited = CodexUserConfigEditor.Apply(original, @"C:\Users\Ada\.codex\llm gateway\catalog.json", 8317, @"C:\Users\Ada\.codex\llm gateway\key.ps1");

        Assert.True(edited.IndexOf("model_catalog_json =", StringComparison.Ordinal) < edited.IndexOf("[features]", StringComparison.Ordinal));
        Assert.Contains("# user's header", edited);
        Assert.Contains("model = \"gpt-6-luna\"", edited);
        Assert.Contains("web_search = true", edited);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(edited));
    }

    [Fact]
    public void Apply_serializes_windows_paths_as_toml_basic_strings()
    {
        var edited = CodexUserConfigEditor.Apply("", "C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\catalog.json", 8317, "C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\auth.ps1");

        Assert.Equal("\"C:\\\\Users\\\\Ada\\\\.codex\\\\LLM \\\"Gateway\\\"\\\\catalog.json\"", CodexUserConfigEditor.QuoteTomlString("C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\catalog.json"));
        Assert.Contains("model_catalog_json = " + CodexUserConfigEditor.QuoteTomlString("C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\catalog.json"), edited);
        Assert.Contains(CodexUserConfigEditor.QuoteTomlString("C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\auth.ps1"), edited);
    }

    [Fact]
    public void Apply_uses_codex_command_auth_schema_and_upgrades_legacy_array_command()
    {
        var applied = CodexUserConfigEditor.Apply(string.Empty, "catalog.json", 8317, "auth.ps1");

        Assert.Contains("command = \"powershell.exe\"", applied);
        Assert.Contains("args = [\"-NoLogo\", \"-NoProfile\", \"-NonInteractive\", \"-ExecutionPolicy\", \"Bypass\", \"-File\", \"auth.ps1\"]", applied);
        Assert.DoesNotContain("requires_openai_auth", applied);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(applied));

        var lines = applied.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var commandIndex = lines.IndexOf("command = \"powershell.exe\"");
        Assert.True(commandIndex >= 0);
        var legacyCommand = new[] { "powershell.exe", "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", "auth.ps1" };
        lines[commandIndex] = "command = [" + string.Join(", ", legacyCommand.Select(CodexUserConfigEditor.QuoteTomlString)) + "]";
        lines.RemoveAt(commandIndex + 1);
        var authTableIndex = lines.IndexOf("[model_providers.llm_gateway.auth]");
        Assert.True(authTableIndex > 0);
        lines.Insert(authTableIndex, "requires_openai_auth = false");

        var providerStart = lines.IndexOf("# BEGIN LLM Gateway Codex provider v1");
        var providerEnd = lines.IndexOf("# END LLM Gateway Codex provider v1");
        Assert.True(providerStart >= 0 && providerEnd > providerStart);
        var body = lines.Skip(providerStart + 2).Take(providerEnd - providerStart - 2);
        lines[providerStart + 1] = "# llm-gateway-provider-sha256: " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", body))));
        var legacy = string.Join("\n", lines);

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(legacy));
        Assert.DoesNotContain("BEGIN LLM Gateway", CodexUserConfigEditor.Restore(legacy));
        var upgraded = CodexUserConfigEditor.Apply(legacy, "catalog.json", 8318, "auth-v2.ps1");
        Assert.Contains("base_url = \"http://127.0.0.1:8318/v1\"", upgraded);
        Assert.Contains("command = \"powershell.exe\"", upgraded);
        Assert.Contains("args = [\"-NoLogo\"", upgraded);
        Assert.DoesNotContain("requires_openai_auth", upgraded);
    }

    [Fact]
    public void Apply_caches_the_credential_command_bearer_token()
    {
        var applied = CodexUserConfigEditor.Apply(string.Empty, "catalog.json", 8317, "auth.ps1");

        var lines = applied.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var authIndex = lines.IndexOf("[model_providers.llm_gateway.auth]");
        Assert.True(authIndex >= 0);
        // The credential command has to start a process; without a refresh
        // interval Codex reruns it for every single request.
        Assert.Equal("refresh_interval_ms = 600000", lines[authIndex + 3]);
        Assert.Equal("timeout_ms = 30000", lines[authIndex + 4]);
    }

    [Fact]
    public void Restore_accepts_a_provider_block_from_the_previous_gateway_revision()
    {
        // Exact body of the first shipped provider revision, which had no
        // credential-cache fields and used the earlier command form.
        const string legacyBody =
            "\n[model_providers.llm_gateway]\n" +
            "name = \"LLM Gateway\"\n" +
            "base_url = \"http://127.0.0.1:8317/v1\"\n" +
            "wire_api = \"responses\"\n" +
            "[model_providers.llm_gateway.auth]\n" +
            "command = \"powershell.exe\"\n" +
            "args = [\"-NoLogo\", \"-NoProfile\", \"-NonInteractive\", \"-ExecutionPolicy\", \"Bypass\", \"-File\", \"C:\\\\Users\\\\Ada\\\\.codex\\\\get-api-key.ps1\"]";
        const string legacyHash = "0C57474BA0C9A034BD42E24E7BD523E3A156497F7A4B049C19103CD9BF9B826D";

        var applied = CodexUserConfigEditor.Apply("# keep\nmodel_provider = \"openai\"\n[features]\nx = true\n", "catalog.json", 8317, "auth.ps1");
        var lines = applied.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var begin = lines.IndexOf("# BEGIN LLM Gateway Codex provider v1");
        var end = lines.IndexOf("# END LLM Gateway Codex provider v1");
        Assert.True(begin >= 0 && end > begin);

        var legacyLines = lines.Take(begin + 1)
            .Append("# llm-gateway-provider-sha256: " + legacyHash)
            .Concat(legacyBody.Split('\n'))
            .Append("# END LLM Gateway Codex provider v1")
            .Concat(lines.Skip(end + 1))
            .ToList();
        var legacy = string.Join("\n", legacyLines);

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(legacy));
        var restored = CodexUserConfigEditor.Restore(legacy);
        Assert.Contains("model_provider = \"openai\"", restored);
        Assert.DoesNotContain("BEGIN LLM Gateway", restored);

        // Any other recorded hash still means the block was edited by hand.
        var tampered = legacy.Replace(legacyHash, new string('A', 64), StringComparison.Ordinal);
        Assert.Equal(CodexUserConfigStatus.Invalid, CodexUserConfigEditor.Inspect(tampered));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Restore(tampered));
    }

    [Fact]
    public void Apply_is_idempotent_for_same_inputs()
    {
        var once = CodexUserConfigEditor.Apply("# keep\n[features]\nx = true\n", @"C:\Users\Ada\.codex\models.json", 8317, @"C:\Users\Ada\.codex\auth.ps1");

        var twice = CodexUserConfigEditor.Apply(once, @"C:\Users\Ada\.codex\models.json", 8317, @"C:\Users\Ada\.codex\auth.ps1");

        Assert.Equal(once, twice);
    }

    [Fact]
    public void Apply_refuses_duplicate_root_settings_and_foreign_gateway_provider()
    {
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(
            "model_provider = \"openai\"\nmodel_provider = \"other\"\n", "catalog.json", 8317, "auth.ps1"));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(
            "[model_providers.llm_gateway]\nname = \"mine\"\n", "catalog.json", 8317, "auth.ps1"));
    }

    [Fact]
    public void Apply_and_restore_refuse_managed_value_edits()
    {
        var edited = CodexUserConfigEditor.Apply("", "catalog.json", 8317, "auth.ps1")
            .Replace("model_provider = \"llm_gateway\"", "model_provider = \"openai\"", StringComparison.Ordinal);

        Assert.Equal(CodexUserConfigStatus.Invalid, CodexUserConfigEditor.Inspect(edited));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(edited, "catalog.json", 8317, "auth.ps1"));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Restore(edited));
    }

    [Fact]
    public void Restore_removes_only_managed_blocks_and_restores_previous_root_values_after_unrelated_edits()
    {
        const string original = "# user comment\nmodel_provider = \"openai\"\n# preserve this exact position\nmodel = \"gpt-6-luna\"\nmodel_catalog_json = \"old-models.json\"\n\n[features]\nweb_search = true\n";
        var applied = CodexUserConfigEditor.Apply(original, @"C:\Users\Ada\.codex\models.json", 8317, @"C:\Users\Ada\.codex\auth.ps1");
        applied = applied.Replace("web_search = true", "web_search = false\n# user changed this after integration", StringComparison.Ordinal);

        var restored = CodexUserConfigEditor.Restore(applied);

        Assert.Contains("model_provider = \"openai\"", restored);
        Assert.Contains("model_catalog_json = \"old-models.json\"", restored);
        Assert.Contains("model = \"gpt-6-luna\"", restored);
        Assert.True(restored.IndexOf("# preserve this exact position", StringComparison.Ordinal) < restored.IndexOf("model_catalog_json = \"old-models.json\"", StringComparison.Ordinal));
        Assert.Contains("web_search = false", restored);
        Assert.Contains("# user changed this after integration", restored);
        Assert.DoesNotContain("BEGIN LLM Gateway", restored);
        Assert.Equal(CodexUserConfigStatus.NotApplied, CodexUserConfigEditor.Inspect(restored));
    }

    [Fact]
    public void Restore_preserves_exact_root_comment_order_when_config_was_not_otherwise_changed()
    {
        const string original = "# first\nmodel_provider = \"openai\"\n# between\nmodel = \"gpt-6-luna\"\nmodel_catalog_json = \"old.json\"\n[features]\nx = true\n";

        var restored = CodexUserConfigEditor.Restore(CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1"));

        Assert.Equal(original, restored);
    }

    [Fact]
    public void Restore_does_not_remove_user_config_when_there_were_no_prior_root_settings()
    {
        const string original = "# keep me\n\n[features]\nx = true\n";

        var restored = CodexUserConfigEditor.Restore(CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1"));

        Assert.Equal(original, restored);
    }

    [Fact]
    public void Restore_preserves_missing_final_newline_and_empty_original_config()
    {
        const string original = "# user config without final newline";

        var restored = CodexUserConfigEditor.Restore(CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1"));

        Assert.Equal(original, restored);
        Assert.Equal(string.Empty, CodexUserConfigEditor.Restore(CodexUserConfigEditor.Apply(string.Empty, "catalog.json", 8317, "auth.ps1")));
    }

    [Fact]
    public void Apply_ignores_table_like_text_inside_balanced_multiline_strings()
    {
        var original = "instructions = \"\"\"\n[not_a_real_table]\nmodel_provider = \\\"openai\\\"\n\"\"\"\n[features]\nweb_search = true\n";

        var edited = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");

        Assert.True(edited.IndexOf("model_catalog_json =", StringComparison.Ordinal) < edited.IndexOf("[features]", StringComparison.Ordinal));
        Assert.Contains("[not_a_real_table]\nmodel_provider = \\\"openai\\\"", edited);
    }

    [Fact]
    public void Apply_refuses_unterminated_multiline_strings_instead_of_guessing_table_boundary()
    {
        const string original = "instructions = \"\"\"\n[features]\nweb_search = true\n";

        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1"));
    }

    [Fact]
    public void Apply_does_not_mistake_multiline_array_rows_for_table_headers()
    {
        const string original = "items = [\n  [1, 2],\n  [3, 4]\n]\n[features]\nx = true\n";

        var edited = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");

        Assert.True(edited.IndexOf("model_catalog_json =", StringComparison.Ordinal) < edited.IndexOf("[features]", StringComparison.Ordinal));
        Assert.Equal(original, CodexUserConfigEditor.Restore(edited));
    }

    [Fact]
    public void Restore_preserves_legacy_carriage_return_line_endings()
    {
        const string original = "# legacy\rmodel = \"gpt-6-luna\"\r[features]\rx = true\r";

        var restored = CodexUserConfigEditor.Restore(CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1"));

        Assert.Equal(original, restored);
    }
}
