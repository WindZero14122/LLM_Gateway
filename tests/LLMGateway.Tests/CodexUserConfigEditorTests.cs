using LLMGateway.Core;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Tests;

public sealed class CodexUserConfigEditorTests
{
    /// <summary>
    /// A configuration shaped like a real user profile before the integration:
    /// unrelated root keys, foreign tables, and no Gateway keys.
    /// </summary>
    private const string RealisticOriginal = """
        model_reasoning_effort = "none"
        model = "小米MiMo/MiMo-v2.6-Flash"
        model_provider = "openai"
        notify = [ "C:\\Tools\\notify.exe", "turn-ended" ]

        [desktop]
        followUpQueueMode = "queue"

        [projects.'e:\07code\llm gateway']
        trust_level = "trusted"

        [mcp_servers.node_repl]
        command = 'C:\\Tools\\node_repl.exe'
        """;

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
    public void Apply_selects_the_gateway_responses_provider_with_local_command_auth()
    {
        var applied = CodexUserConfigEditor.Apply(RealisticOriginal, @"C:\Users\Ada\.codex\llm-gateway-integration\models.json", 8317, "auth.ps1");

        Assert.Contains("model_provider = \"llm_gateway\"", applied);
        Assert.Contains("model_catalog_json = \"C:\\\\Users\\\\Ada\\\\.codex\\\\llm-gateway-integration\\\\models.json\"", applied);
        Assert.DoesNotContain("openai_base_url =", applied);
        Assert.Contains("[model_providers.llm_gateway]", applied);
        Assert.Contains("base_url = \"http://127.0.0.1:8317/v1\"", applied);
        Assert.Contains("wire_api = \"responses\"", applied);
        Assert.Contains("[model_providers.llm_gateway.auth]", applied);
        Assert.Contains("command = \"powershell.exe\"", applied);
        Assert.Contains("args = [\"-NoProfile\", \"-NonInteractive\", \"-ExecutionPolicy\", \"Bypass\", \"-File\", \"auth.ps1\"]", applied);
        Assert.DoesNotContain("requires_openai_auth", applied);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(applied));
    }

    [Fact]
    public void Apply_preserves_unrelated_root_keys_and_tables()
    {
        var applied = CodexUserConfigEditor.Apply(RealisticOriginal, "catalog.json", 8317, "auth.ps1");

        Assert.Contains("model_reasoning_effort = \"none\"", applied);
        Assert.Contains("model = \"小米MiMo/MiMo-v2.6-Flash\"", applied);
        Assert.Contains("notify = [", applied);
        Assert.Contains("[projects.'e:\\07code\\llm gateway']", applied);
        Assert.Contains("command = 'C:\\\\Tools\\\\node_repl.exe'", applied);
    }

    [Fact]
    public void Apply_migrates_unicode_model_to_catalog_slug_and_restore_recovers_exact_original_line()
    {
        const string original = "# model choice\r\nmodel = \"小米MiMo/MiMo-v2.6-Flash\" # keep spacing\r\n[features]\r\nx = true\r\n";
        var slug = CodexModelIdAlias.ToSlug("小米MiMo/MiMo-v2.6-Flash");
        var catalog = $$"""{"models":[{"slug":"{{slug}}","display_name":"小米MiMo/MiMo-v2.6-Flash"}]}""";

        var applied = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1", catalog);

        Assert.Contains($"model = \"{slug}\"", applied);
        Assert.DoesNotContain("model = \"小米MiMo/MiMo-v2.6-Flash\"", applied);
        Assert.Equal(original, CodexUserConfigEditor.Restore(applied));
    }

    [Fact]
    public void Apply_keeps_unknown_unicode_model_and_restore_preserves_its_original_line()
    {
        const string original = "model = \"未知模型/不在目录\"  # user's comment\n[features]\nx = true\n";
        const string catalog = """{"models":[{"slug":"known","display_name":"Known model"}]}""";

        var applied = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1", catalog);

        Assert.Contains("model = \"未知模型/不在目录\"  # user's comment", applied);
        Assert.Equal(original, CodexUserConfigEditor.Restore(applied));
    }

    [Fact]
    public void Apply_and_refresh_style_reapply_migrate_selection_inside_existing_v1_block_without_duplicate_keys()
    {
        const string original = "model = \"小米MiMo/MiMo-v2.6-Flash\"\n[features]\nx = true\n";
        var slug = CodexModelIdAlias.ToSlug("小米MiMo/MiMo-v2.6-Flash");
        var catalog = $$"""{"models":[{"slug":"{{slug}}","display_name":"小米MiMo/MiMo-v2.6-Flash"}]}""";
        var applied = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");
        var refreshed = CodexUserConfigEditor.Apply(applied, "catalog.json", 8317, "auth.ps1", catalog);

        Assert.Equal(1, refreshed.Split("model =", StringSplitOptions.None).Length - 1);
        Assert.Contains($"model = \"{slug}\"", refreshed);
        Assert.Equal(original, CodexUserConfigEditor.Restore(refreshed));
    }

    [Fact]
    public void Refresh_migrates_model_left_outside_the_previous_three_key_managed_block()
    {
        const string original = "# keep\nmodel = \"小米MiMo/MiMo-v2.6-Flash\"\n[features]\nx = true\n";
        var oldBlock = CodexUserConfigEditor.Apply("# keep\n[features]\nx = true\n", "catalog.json", 8317, "auth.ps1");
        var legacy = oldBlock.Replace(
            "# END LLM Gateway Codex root settings v1\n",
            "# END LLM Gateway Codex root settings v1\nmodel = \"小米MiMo/MiMo-v2.6-Flash\"\n",
            StringComparison.Ordinal);
        var slug = CodexModelIdAlias.ToSlug("小米MiMo/MiMo-v2.6-Flash");
        var catalog = $$"""{"models":[{"slug":"{{slug}}","display_name":"小米MiMo/MiMo-v2.6-Flash"}]}""";

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(legacy));
        var refreshed = CodexUserConfigEditor.Apply(legacy, "catalog.json", 8317, "auth.ps1", catalog);
        Assert.Equal(1, refreshed.Split("model =", StringSplitOptions.None).Length - 1);
        Assert.Contains($"model = \"{slug}\"", refreshed);
        Assert.Equal(original, CodexUserConfigEditor.Restore(refreshed));
    }

    [Fact]
    public void ReadManagedGatewayPort_preserves_the_current_port_for_catalog_refresh()
    {
        var applied = CodexUserConfigEditor.Apply("", "catalog.json", 8321, "auth.ps1");

        Assert.Equal(8321, CodexUserConfigEditor.ReadManagedGatewayPort(applied));
    }

    [Fact]
    public void Inspect_rejects_a_missing_provider_block_for_the_gateway_root()
    {
        var applied = CodexUserConfigEditor.Apply("", "catalog.json", 8317, "auth.ps1");
        var lines = applied.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var providerStart = lines.IndexOf("# BEGIN LLM Gateway Codex provider v1");
        var providerEnd = lines.IndexOf("# END LLM Gateway Codex provider v1");
        Assert.True(providerStart >= 0 && providerEnd > providerStart);
        lines.RemoveRange(providerStart, providerEnd - providerStart + 1);
        var missingProvider = string.Join("\n", lines);

        Assert.Equal(CodexUserConfigStatus.Invalid, CodexUserConfigEditor.Inspect(missingProvider));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(missingProvider, "catalog.json", 8317, "auth.ps1"));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.ReadManagedGatewayPort(missingProvider));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Restore(missingProvider));
    }

    [Fact]
    public void Inspect_rejects_a_provider_block_moved_before_the_managed_root()
    {
        var applied = CodexUserConfigEditor.Apply("", "catalog.json", 8317, "auth.ps1");
        var lines = applied.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var providerStart = lines.IndexOf("# BEGIN LLM Gateway Codex provider v1");
        var providerEnd = lines.IndexOf("# END LLM Gateway Codex provider v1");
        Assert.True(providerStart >= 0 && providerEnd > providerStart);
        var providerBlock = lines.Skip(providerStart).Take(providerEnd - providerStart + 1).ToArray();
        lines.RemoveRange(providerStart, providerBlock.Length);
        var rootStart = lines.IndexOf("# BEGIN LLM Gateway Codex root settings v1");
        Assert.True(rootStart >= 0);
        lines.InsertRange(rootStart, providerBlock);
        var movedProvider = string.Join("\n", lines);

        Assert.Equal(CodexUserConfigStatus.Invalid, CodexUserConfigEditor.Inspect(movedProvider));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(movedProvider, "catalog.json", 8317, "auth.ps1"));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.ReadManagedGatewayPort(movedProvider));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Restore(movedProvider));
    }

    [Fact]
    public void Apply_migrates_legacy_openai_redirect_hash_idempotently_and_restore_recovers_exact_original()
    {
        const string original = "# keep\nmodel_provider = \"openai\"\nopenai_base_url = \"http://127.0.0.1:8080/v1\"\nmodel = \"gpt-6-luna\"\n[features]\nx = true\n";
        var current = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");
        var legacyOpenAiRedirect = ConvertToLegacyOpenAiRedirect(current, 8317);
        var olderSaltedOpenAiRedirect = ConvertToLegacyOpenAiRedirect(current, 8317, saltRootHashWithOpenAi: true);

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(legacyOpenAiRedirect));
        Assert.Equal(8317, CodexUserConfigEditor.ReadManagedGatewayPort(legacyOpenAiRedirect));
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(olderSaltedOpenAiRedirect));

        var migrated = CodexUserConfigEditor.Apply(legacyOpenAiRedirect, "catalog.json", 8319, "auth.ps1");
        Assert.Contains("model_provider = \"llm_gateway\"", migrated);
        Assert.DoesNotContain("openai_base_url =", migrated);
        Assert.Contains("base_url = \"http://127.0.0.1:8319/v1\"", migrated);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(migrated));
        Assert.Equal(8319, CodexUserConfigEditor.ReadManagedGatewayPort(migrated));
        Assert.Equal(migrated, CodexUserConfigEditor.Apply(migrated, "catalog.json", 8319, "auth.ps1"));
        Assert.Equal(original, CodexUserConfigEditor.Restore(migrated));
    }

    [Fact]
    public void Codex_can_change_selected_model_without_invalidating_gateway_routing_block()
    {
        const string original = "model = \"gpt-6-luna\"\n";
        var applied = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");
        var changed = applied.Replace("model = \"gpt-6-luna\"", "model = \"gpt-6-sol\"", StringComparison.Ordinal);

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(changed));
        Assert.Equal(original, CodexUserConfigEditor.Restore(changed));
    }

    [Fact]
    public void Apply_hides_an_existing_openai_base_url_and_restore_puts_it_back()
    {
        const string original = "model_provider = \"openai\"\nopenai_base_url = \"http://127.0.0.1:8080/v1\"\nmodel = \"gpt-6-luna\"\n";

        var applied = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");
        Assert.Contains("model_provider = \"llm_gateway\"", applied);
        Assert.Contains("base_url = \"http://127.0.0.1:8317/v1\"", applied);
        Assert.DoesNotContain("openai_base_url =", applied);

        var restored = CodexUserConfigEditor.Restore(applied);
        Assert.Equal(original, restored);
        Assert.Equal(CodexUserConfigStatus.NotApplied, CodexUserConfigEditor.Inspect(restored));
    }

    [Fact]
    public void Apply_serializes_windows_paths_as_toml_basic_strings()
    {
        var edited = CodexUserConfigEditor.Apply("", "C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\catalog.json", 8317, "C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\auth.ps1");

        Assert.Equal("\"C:\\\\Users\\\\Ada\\\\.codex\\\\LLM \\\"Gateway\\\"\\\\catalog.json\"", CodexUserConfigEditor.QuoteTomlString("C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\catalog.json"));
        Assert.Contains("model_catalog_json = " + CodexUserConfigEditor.QuoteTomlString("C:\\Users\\Ada\\.codex\\LLM \"Gateway\"\\catalog.json"), edited);
    }

    [Fact]
    public void Apply_refuses_a_foreign_llm_gateway_provider_table()
    {
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(
            "[model_providers.llm_gateway]\nname = \"mine\"\n", "catalog.json", 8317, "auth.ps1"));
    }

    [Fact]
    public void Apply_is_idempotent_for_same_inputs()
    {
        var once = CodexUserConfigEditor.Apply("# keep\n[features]\nx = true\n", @"C:\Users\Ada\.codex\models.json", 8317, @"C:\Users\Ada\.codex\auth.ps1");

        var twice = CodexUserConfigEditor.Apply(once, @"C:\Users\Ada\.codex\models.json", 8317, @"C:\Users\Ada\.codex\auth.ps1");

        Assert.Equal(once, twice);
    }

    [Fact]
    public void Apply_refuses_duplicate_root_settings()
    {
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(
            "model_provider = \"openai\"\nmodel_provider = \"other\"\n", "catalog.json", 8317, "auth.ps1"));
    }

    [Fact]
    public void Apply_and_restore_refuse_managed_value_edits()
    {
        var edited = CodexUserConfigEditor.Apply("", "catalog.json", 8317, "auth.ps1")
            .Replace("base_url = \"http://127.0.0.1:8317/v1\"", "base_url = \"http://evil.example/v1\"", StringComparison.Ordinal);

        Assert.Equal(CodexUserConfigStatus.Invalid, CodexUserConfigEditor.Inspect(edited));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Apply(edited, "catalog.json", 8317, "auth.ps1"));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.ReadManagedGatewayPort(edited));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.Restore(edited));
    }

    [Fact]
    public void Restore_removes_only_managed_settings_and_restores_previous_root_values_after_unrelated_edits()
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
        Assert.DoesNotContain("openai_base_url", restored);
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
        const string original = "instructions = \"\"\"\n[not_a_real_table]\nmodel_provider = \\\"openai\\\"\n\"\"\"\n[features]\nweb_search = true\n";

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
        const string original = "# legacy\r\nmodel = \"gpt-6-luna\"\r\n[features]\r\nx = true\r\n";

        var restored = CodexUserConfigEditor.Restore(CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1"));

        Assert.Equal(original, restored);
    }

    [Fact]
    public void Restore_accepts_the_previous_root_and_provider_block_revision()
    {
        // Exact shape written by the earlier command-backed provider revision:
        // a two-key root block plus a credential table.
        const string legacyCatalogLine = "model_catalog_json = \"C:\\\\Users\\\\Ada\\\\.codex\\\\models.json\"";
        const string legacyRootSettings =
            "model_provider = \"llm_gateway\"\n" + legacyCatalogLine;
        var previousRoot = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"ModelProviderLine\":\"model_provider = \\\"openai\\\"\",\"ModelCatalogJsonLine\":null,\"OriginalFinalNewline\":true}"));
        const string legacyProviderHash = "0C57474BA0C9A034BD42E24E7BD523E3A156497F7A4B049C19103CD9BF9B826D";
        var legacyProviderBody =
            "\n[model_providers.llm_gateway]\n" +
            "name = \"LLM Gateway\"\n" +
            "base_url = \"http://127.0.0.1:8317/v1\"\n" +
            "wire_api = \"responses\"\n" +
            "[model_providers.llm_gateway.auth]\n" +
            "command = \"powershell.exe\"\n" +
            "args = [\"-NoLogo\", \"-NoProfile\", \"-NonInteractive\", \"-ExecutionPolicy\", \"Bypass\", \"-File\", \"C:\\\\Users\\\\Ada\\\\.codex\\\\auth.ps1\"]";

        var legacy = string.Join("\n",
        [
            "# BEGIN LLM Gateway Codex root settings v1",
            "# llm-gateway-previous-root-base64: " + previousRoot,
            "# llm-gateway-root-sha256: " + Hash(legacyRootSettings),
            legacyRootSettings,
            "# END LLM Gateway Codex root settings v1",
            "# llm-gateway-prior-root-slot: model_provider",
            "model = \"gpt-6-luna\"",
            "# BEGIN LLM Gateway Codex provider v1",
            "# llm-gateway-provider-sha256: " + legacyProviderHash,
            legacyProviderBody,
            "# END LLM Gateway Codex provider v1",
            string.Empty,
        ]);

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(legacy));

        var restored = CodexUserConfigEditor.Restore(legacy);
        Assert.Contains("model_provider = \"openai\"", restored);
        Assert.Contains("model = \"gpt-6-luna\"", restored);
        Assert.DoesNotContain("BEGIN LLM Gateway", restored);
        Assert.DoesNotContain("model_providers.llm_gateway", restored);

        // Reapplying migrates the intact provider into the current managed
        // block and remains idempotent; restore still recovers the old root.
        var upgraded = CodexUserConfigEditor.Apply(legacy, "catalog.json", 8319, "auth.ps1");
        Assert.Contains("model_provider = \"llm_gateway\"", upgraded);
        Assert.Contains("base_url = \"http://127.0.0.1:8319/v1\"", upgraded);
        Assert.Contains("command = \"powershell.exe\"", upgraded);
        Assert.DoesNotContain("requires_openai_auth", upgraded);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(upgraded));
        Assert.Equal(upgraded, CodexUserConfigEditor.Apply(upgraded, "catalog.json", 8319, "auth.ps1"));
        Assert.Equal(restored, CodexUserConfigEditor.Restore(upgraded));
    }

    [Fact]
    public void Inspect_reports_invalid_when_only_one_managed_marker_remains()
    {
        var applied = CodexUserConfigEditor.Apply("", "catalog.json", 8317, "auth.ps1");
        var tampered = applied.Replace("# END LLM Gateway Codex root settings v1", "# END LLM Gateway Codex root settings v2", StringComparison.Ordinal);

        Assert.Equal(CodexUserConfigStatus.Invalid, CodexUserConfigEditor.Inspect(tampered));
    }

    [Fact]
    public void Native_context_values_apply_offline_replace_and_remove_without_losing_other_lines()
    {
        const string original = "# context\nmodel = \"gpt-6-luna\"\n[features]\nx = true\n";

        var withContext = CodexUserConfigEditor.ApplyNativeContext(original, 372_000, null);
        Assert.Equal(original, CodexUserConfigEditor.ApplyNativeContext(withContext, null, null));
        var edited = CodexUserConfigEditor.ApplyNativeContext(original, 400_000, 360_000);

        Assert.Contains("model_context_window = 400000", edited);
        Assert.Contains("model_auto_compact_token_limit = 360000", edited);
        Assert.Contains("model = \"gpt-6-luna\"", edited);
        Assert.Equal(new CodexUserConfigNativeContext(400_000, 360_000, false), CodexUserConfigEditor.ReadNativeContext(edited));
        Assert.Equal(new CodexUserConfigNativeContext(372_000, null, false), CodexUserConfigEditor.ReadNativeContext(withContext));
    }

    [Fact]
    public void Native_context_rejects_duplicates_and_invalid_numbers_but_does_not_own_compact_ratio()
    {
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.ReadNativeContext(
            "model_context_window = 1\nmodel_context_window = 2\n"));
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.ReadNativeContext(
            "model_context_window = not-a-number\n"));
        Assert.Throws<ArgumentException>(() => CodexUserConfigEditor.ApplyNativeContext("", 100_000, 120_000));
        Assert.Equal(110_000, CodexUserConfigEditor.ReadNativeContext(
            "model_context_window = 100000\nmodel_auto_compact_token_limit = 110000\n").AutoCompactTokenLimit);
        Assert.Throws<InvalidOperationException>(() => CodexUserConfigEditor.ApplyNativeContext(
            "model_context_window = 100000\nmodel_context_window = 100000\n", 200_000, 180_000));
    }

    [Fact]
    public void Legacy_managed_compact_override_is_removed_but_restore_anchor_is_preserved()
    {
        const string original = "model = \"gpt-6-luna\"\nmodel_context_window = 372000\nmodel_auto_compact_token_limit = 330000\n[features]\nx = true\n";
        var managed = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");
        managed = CodexUserConfigEditor.ApplyNativeContext(managed, 372_000, 330_000);

        var normalized = CodexUserConfigEditor.ApplyContextWindowOnly(managed, 400_000);

        Assert.DoesNotContain("model_auto_compact_token_limit =", normalized, StringComparison.Ordinal);
        Assert.Contains("model_context_window = 400000", normalized);
        Assert.Equal(new CodexUserConfigNativeContext(400_000, null, true), CodexUserConfigEditor.ReadNativeContext(normalized));
        Assert.Equal(original, CodexUserConfigEditor.Restore(normalized));
    }

    [Fact]
    public void Removing_managed_context_window_restores_only_its_preserved_value()
    {
        const string original = "model = \"gpt-6-luna\"\nmodel_context_window = 372000\n[features]\nx = true\n";
        var managed = CodexUserConfigEditor.Apply(original, "catalog.json", 8317, "auth.ps1");
        var changed = CodexUserConfigEditor.ApplyContextWindowOnly(managed, 400_000);

        var removed = CodexUserConfigEditor.RemoveContextWindowOverride(changed);

        Assert.Contains("model_context_window = 372000", removed);
        Assert.Equal(original, CodexUserConfigEditor.Restore(removed));
    }

    [Fact]
    public void Reapplying_legacy_block_absorbs_native_context_keys_and_restore_recovers_them()
    {
        const string original = "model = \"gpt-6-luna\"\nmodel_context_window = 372000\nmodel_auto_compact_token_limit = 330000\n[features]\nx = true\n";
        // A pre-context managed block preserved only provider/catalog/model keys.
        var managed = CodexUserConfigEditor.Apply("model = \"gpt-6-luna\"\n[features]\nx = true\n",
            "catalog.json", 8317, "auth.ps1");

        // Reproduce a pre-context block: remove both assignments from the
        // managed block and place their user values outside it.
        var legacyLines = managed.Split('\n').Where(line =>
            !line.StartsWith("model_context_window =", StringComparison.Ordinal) &&
            !line.StartsWith("model_auto_compact_token_limit =", StringComparison.Ordinal)).ToList();
        var settingsStart = legacyLines.FindIndex(line => line == "# BEGIN LLM Gateway Codex root settings v1") + 3;
        var settingsEnd = legacyLines.FindIndex(line => line == "# END LLM Gateway Codex root settings v1");
        // Root-block integrity has intentionally ignored the model slot since
        // Codex began changing that selection in place while connected.
        var settings = legacyLines.Skip(settingsStart).Take(settingsEnd - settingsStart)
            .Where(line => !line.StartsWith("model =", StringComparison.Ordinal))
            .ToArray();
        // Keep the older block internally valid and only vary ownership.
        legacyLines[settingsStart - 1] = "# llm-gateway-root-sha256: " + Hash(string.Join("\n", settings));
        var features = legacyLines.FindIndex(line => line == "[features]");
        legacyLines.InsertRange(features, ["model_context_window = 372000", "model_auto_compact_token_limit = 330000"]);
        var legacy = string.Join("\n", legacyLines);

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(legacy));
        Assert.Equal(new CodexUserConfigNativeContext(372000, 330000, true), CodexUserConfigEditor.ReadNativeContext(legacy));
        var upgraded = CodexUserConfigEditor.Apply(legacy, "catalog.json", 8317, "auth.ps1");
        Assert.Contains("model_context_window = 372000", upgraded);
        Assert.Contains("# llm-gateway-prior-root-slot: model_context_window", upgraded);
        Assert.Equal(original, CodexUserConfigEditor.Restore(upgraded));
    }

    private static string Hash(string settings) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings)));

    private static string ConvertToLegacyOpenAiRedirect(string current, int gatewayPort, bool saltRootHashWithOpenAi = false)
    {
        var lines = current.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var providerStart = lines.IndexOf("# BEGIN LLM Gateway Codex provider v1");
        var providerEnd = lines.IndexOf("# END LLM Gateway Codex provider v1");
        if (providerStart < 0 || providerEnd <= providerStart)
            throw new InvalidOperationException("The generated configuration has no managed provider block.");
        lines.RemoveRange(providerStart, providerEnd - providerStart + 1);

        var rootStart = lines.IndexOf("# BEGIN LLM Gateway Codex root settings v1");
        var rootEnd = lines.IndexOf("# END LLM Gateway Codex root settings v1");
        if (rootStart < 0 || rootEnd <= rootStart)
            throw new InvalidOperationException("The generated configuration has no managed root block.");
        var providerLine = lines.FindIndex(rootStart + 3, rootEnd - rootStart - 3,
            line => line.StartsWith("model_provider = ", StringComparison.Ordinal));
        var catalogLine = lines.FindIndex(rootStart + 3, rootEnd - rootStart - 3,
            line => line.StartsWith("model_catalog_json = ", StringComparison.Ordinal));
        if (providerLine < 0 || catalogLine < 0)
            throw new InvalidOperationException("The generated root block is missing required settings.");
        lines[providerLine] = "model_provider = \"openai\"";
        lines.Insert(catalogLine + 1, "openai_base_url = \"http://127.0.0.1:" + gatewayPort + "/v1\"");

        rootEnd++;
        var settings = lines.Skip(rootStart + 3).Take(rootEnd - rootStart - 3).ToArray();
        string[] hashInput = saltRootHashWithOpenAi
            ? [.. settings, "openai"]
            : settings.Where(static line => !line.StartsWith("model = ", StringComparison.Ordinal)).ToArray();
        lines[rootStart + 2] = "# llm-gateway-root-sha256: " + Hash(string.Join("\n", hashInput));
        return string.Join("\n", lines);
    }
}
