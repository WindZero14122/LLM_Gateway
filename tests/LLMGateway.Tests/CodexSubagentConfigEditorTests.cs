using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexSubagentConfigEditorTests
{
    private const string RealisticConfigWithAgents = """
        model_reasoning_effort = "max"
        model_verbosity = "medium"

        [desktop]
        followUpQueueMode = "queue"

        [agents]
        # Native Codex subagent defaults; keep these independent of external routers
        default_subagent_model = "gpt-6-luna"
        default_subagent_reasoning_effort = "high"

        [projects.'e:\07code\llm gateway']
        trust_level = "trusted"
        """;

    private const string RealisticConfigWithoutAgents = """
        model_reasoning_effort = "max"
        model_verbosity = "medium"

        [desktop]
        followUpQueueMode = "queue"

        [projects.'e:\07code\llm gateway']
        trust_level = "trusted"
        """;

    [Fact]
    public void Apply_when_no_agents_table_creates_table_and_managed_block()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "gpt-6-luna",
            ReasoningEffort: "high");

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithoutAgents, target);

        Assert.Contains("[agents]", applied);
        Assert.Contains(CodexSubagentConfigEditor.AgentsBegin, applied);
        Assert.Contains("default_subagent_model = \"gpt-6-luna\"", applied);
        Assert.Contains("default_subagent_reasoning_effort = \"high\"", applied);
        Assert.Contains(CodexSubagentConfigEditor.AgentsEnd, applied);

        var inspection = CodexSubagentConfigEditor.Inspect(applied);
        Assert.Equal(CodexSubagentConfigStatus.Applied, inspection.Status);
        Assert.False(inspection.IsFollowingMain);
        Assert.Equal("gpt-6-luna", inspection.ManagedModelSlug);
        Assert.Equal("high", inspection.ManagedReasoningEffort);
    }

    [Fact]
    public void Apply_with_follow_main_omits_model_and_effort_settings()
    {
        var target = new CodexSubagentTarget(FollowMainAgent: true);

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target);

        Assert.Contains(CodexSubagentConfigEditor.AgentsBegin, applied);
        Assert.Contains(CodexSubagentConfigEditor.AgentsEnd, applied);
        // Inside the managed block, neither model nor effort is emitted
        var inspection = CodexSubagentConfigEditor.Inspect(applied);
        Assert.Equal(CodexSubagentConfigStatus.Applied, inspection.Status);
        Assert.True(inspection.IsFollowingMain);
        Assert.Null(inspection.ManagedModelSlug);
        Assert.Null(inspection.ManagedReasoningEffort);
        Assert.Equal("gpt-6-luna", inspection.PriorModel);
        Assert.Equal("high", inspection.PriorReasoningEffort);
    }

    [Fact]
    public void Apply_with_specific_model_and_auto_effort_omits_effort_line()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "llmgw_codex_Gemini",
            ReasoningEffort: "auto");

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target);

        Assert.Contains("default_subagent_model = \"llmgw_codex_Gemini\"", applied);
        Assert.DoesNotContain("default_subagent_reasoning_effort = \"auto\"", applied);

        var inspection = CodexSubagentConfigEditor.Inspect(applied);
        Assert.Equal(CodexSubagentConfigStatus.Applied, inspection.Status);
        Assert.Equal("llmgw_codex_Gemini", inspection.ManagedModelSlug);
        Assert.Null(inspection.ManagedReasoningEffort);
        Assert.False(inspection.ReasoningFollowsMain);
    }

    [Fact]
    public void Apply_preserves_unrelated_settings_and_comments_in_agents()
    {
        const string config = """
            [agents]
            # Custom comment line
            max_concurrency = 4
            default_subagent_model = "gpt-6-luna"
            """;

        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "deepseek-chat",
            ReasoningEffort: "medium");

        var applied = CodexSubagentConfigEditor.Apply(config, target);

        Assert.Contains("# Custom comment line", applied);
        Assert.Contains("max_concurrency = 4", applied);
        Assert.Contains("default_subagent_model = \"deepseek-chat\"", applied);
        Assert.Contains("default_subagent_reasoning_effort = \"medium\"", applied);
    }

    [Fact]
    public void Restore_recovers_exact_original_config_with_existing_subagent_settings()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "deepseek-chat",
            ReasoningEffort: "high");

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target);
        var restored = CodexSubagentConfigEditor.Restore(applied);

        Assert.Equal(RealisticConfigWithAgents, restored);
    }

    [Fact]
    public void Restore_removes_created_agents_table_if_empty()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "deepseek-chat",
            ReasoningEffort: "high");

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithoutAgents, target);
        var restored = CodexSubagentConfigEditor.Restore(applied);

        Assert.Equal(RealisticConfigWithoutAgents, restored);
    }

    [Fact]
    public void Restore_keeps_created_agents_table_if_user_added_other_settings()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "deepseek-chat");

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithoutAgents, target);

        // Simulate user adding max_concurrency under [agents]
        var userEdited = applied.Replace(
            CodexSubagentConfigEditor.AgentsEnd,
            CodexSubagentConfigEditor.AgentsEnd + Environment.NewLine + "max_concurrency = 8",
            StringComparison.Ordinal);

        var restored = CodexSubagentConfigEditor.Restore(userEdited);

        Assert.Contains("[agents]", restored);
        Assert.Contains("max_concurrency = 8", restored);
        Assert.DoesNotContain(CodexSubagentConfigEditor.AgentsBegin, restored);
    }

    [Fact]
    public void Reapply_with_different_target_preserves_original_pre_gateway_settings()
    {
        var target1 = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "model-1",
            ReasoningEffort: "low");

        var applied1 = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target1);

        var target2 = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "model-2",
            ReasoningEffort: "max");

        var applied2 = CodexSubagentConfigEditor.Apply(applied1, target2);

        Assert.Contains("default_subagent_model = \"model-2\"", applied2);
        Assert.DoesNotContain("default_subagent_model = \"model-1\"", applied2);

        var restored = CodexSubagentConfigEditor.Restore(applied2);
        Assert.Equal(RealisticConfigWithAgents, restored);
    }

    [Fact]
    public void Inspect_returns_not_applied_and_detects_existing_unmanaged_settings()
    {
        var inspection = CodexSubagentConfigEditor.Inspect(RealisticConfigWithAgents);

        Assert.Equal(CodexSubagentConfigStatus.NotApplied, inspection.Status);
        Assert.Equal("gpt-6-luna", inspection.ExistingModel);
        Assert.Equal("high", inspection.ExistingReasoningEffort);
        Assert.False(inspection.HasExternalOverride);
    }

    [Fact]
    public void Inspect_detects_external_override_inside_agents()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "gateway-model",
            ReasoningEffort: "high");

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target);

        // Simulate an external override added outside the managed block
        var overridden = applied.Replace(
            CodexSubagentConfigEditor.AgentsEnd,
            CodexSubagentConfigEditor.AgentsEnd + Environment.NewLine + "default_subagent_model = \"override-model\"",
            StringComparison.Ordinal);

        var inspection = CodexSubagentConfigEditor.Inspect(overridden);
        Assert.Equal(CodexSubagentConfigStatus.Applied, inspection.Status);
        Assert.True(inspection.HasExternalOverride);
        Assert.Equal("override-model", inspection.ExternalModelValue);
    }

    [Fact]
    public void Inspect_detects_tampering_with_invalid_hash()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "gateway-model",
            ReasoningEffort: "high");

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target);
        var tampered = applied.Replace("gateway-model", "tampered-model", StringComparison.Ordinal);

        var inspection = CodexSubagentConfigEditor.Inspect(tampered);
        Assert.Equal(CodexSubagentConfigStatus.Invalid, inspection.Status);
    }

    [Fact]
    public void Interop_with_CodexUserConfigEditor_root_settings_and_subagent_settings()
    {
        var original = RealisticConfigWithAgents;

        // 1. Apply root settings
        var rootApplied = CodexUserConfigEditor.Apply(
            original,
            @"C:\Users\Ada\.codex\models.json",
            8317,
            @"C:\Users\Ada\.codex\auth.ps1");
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(rootApplied));
        Assert.Equal(CodexSubagentConfigStatus.NotApplied, CodexSubagentConfigEditor.Inspect(rootApplied).Status);

        // 2. Apply subagent settings
        var subagentTarget = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "llmgw_codex_Gemini",
            ReasoningEffort: "high");
        var bothApplied = CodexSubagentConfigEditor.Apply(rootApplied, subagentTarget);

        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(bothApplied));
        var subagentInspect = CodexSubagentConfigEditor.Inspect(bothApplied);
        Assert.Equal(CodexSubagentConfigStatus.Applied, subagentInspect.Status);
        Assert.Equal("llmgw_codex_Gemini", subagentInspect.ManagedModelSlug);

        // 3. Re-apply root settings (e.g. catalog refresh)
        var rootRefreshed = CodexUserConfigEditor.Apply(
            bothApplied,
            @"C:\Users\Ada\.codex\models.json",
            8317,
            @"C:\Users\Ada\.codex\auth.ps1");
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(rootRefreshed));
        Assert.Equal(CodexSubagentConfigStatus.Applied, CodexSubagentConfigEditor.Inspect(rootRefreshed).Status);

        // 4. Re-apply subagent settings (e.g. switch to follow main)
        var followMainTarget = new CodexSubagentTarget(FollowMainAgent: true);
        var subagentUpdated = CodexSubagentConfigEditor.Apply(rootRefreshed, followMainTarget);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(subagentUpdated));
        var subagentUpdatedInspect = CodexSubagentConfigEditor.Inspect(subagentUpdated);
        Assert.Equal(CodexSubagentConfigStatus.Applied, subagentUpdatedInspect.Status);
        Assert.True(subagentUpdatedInspect.IsFollowingMain);

        // 5. Restore subagent settings
        var subagentRestored = CodexSubagentConfigEditor.Restore(subagentUpdated);
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(subagentRestored));
        Assert.Equal(CodexSubagentConfigStatus.NotApplied, CodexSubagentConfigEditor.Inspect(subagentRestored).Status);

        // 6. Restore root settings
        var completelyRestored = CodexUserConfigEditor.Restore(subagentRestored);
        Assert.Equal(original, completelyRestored);
    }

    [Fact]
    public void Apply_with_real_user_config_shape_and_restore_recovers_exact_bytes()
    {
        const string userRealConfig = """
            model_reasoning_effort = "max"
            model_verbosity = "medium"
            service_tier = "default"
            # BEGIN LLM Gateway Codex root settings v1
            # llm-gateway-previous-root-base64: eyJtb2RlbCI6Im1vZGVsID0gXHUwMDIyZ3B0LTYuMS1zb2xcdTAwMjIiLCJtb2RlbF9wcm92aWRlciI6Im1vZGVsX3Byb3ZpZGVyID0gXHUwMDIyb3BlbmFpXHUwMDIyIn0=
            # llm-gateway-root-sha256: BEBA3BE1AD1C4E77802A77F87A16D96E8B9200753B4A84FD65A9FC907E1985A6
            model_provider = "openai"
            model_catalog_json = "C:\\Users\\WindZero\\.codex\\llm-gateway-integration\\models.json"
            openai_base_url = "http://127.0.0.1:8317/v1"
            model = "llmgw_codex_QW50aWdyYXZpdHkgT0F1dGgvR2VtaW5pMy44LUZsYXNoLXRpZXJlZA"
            # END LLM Gateway Codex root settings v1
            # llm-gateway-prior-root-slot: model
            # llm-gateway-prior-root-slot: model_provider
            sandbox_mode = "workspace-write"

            [desktop]
            followUpQueueMode = "queue"

            [agents]
            # Native Codex subagent defaults; keep these independent of external routers
            default_subagent_model = "gpt-6-luna"
            default_subagent_reasoning_effort = "high"

            [apps.connector_20205bf7d4e99a89d7154bb849718324]
            enabled = false
            """;

        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "llmgw_codex_QW50aWdyYXZpdHkgT0F1dGgvR2VtaW5pMy44LUZsYXNoLXRpZXJlZA",
            ReasoningEffort: "high");

        var applied = CodexSubagentConfigEditor.Apply(userRealConfig, target);
        Assert.Contains("default_subagent_model = \"llmgw_codex_QW50aWdyYXZpdHkgT0F1dGgvR2VtaW5pMy44LUZsYXNoLXRpZXJlZA\"", applied);
        Assert.Contains(CodexSubagentConfigEditor.AgentsBegin, applied);

        // Root settings block must remain completely unaffected
        Assert.Equal(CodexUserConfigStatus.Applied, CodexUserConfigEditor.Inspect(applied));

        var restored = CodexSubagentConfigEditor.Restore(applied);
        Assert.Equal(userRealConfig, restored);
    }

    [Fact]
    public void Apply_throws_when_duplicate_agents_tables_exist()
    {
        const string duplicateTables = """
            [agents]
            default_subagent_model = "gpt-6-luna"

            [agents]
            default_subagent_model = "gpt-6-sol"
            """;

        var target = new CodexSubagentTarget(FollowMainAgent: true);
        Assert.Throws<InvalidOperationException>(() => CodexSubagentConfigEditor.Apply(duplicateTables, target));
    }

    [Fact]
    public void Apply_when_model_follows_main_and_reasoning_is_custom_omits_only_model()
    {
        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ReasoningEffort: "none",
            ModelFollowsMain: true,
            ReasoningFollowsMain: false);

        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target);
        var inspection = CodexSubagentConfigEditor.Inspect(applied);

        Assert.DoesNotContain("default_subagent_model =", applied[applied.IndexOf(CodexSubagentConfigEditor.AgentsBegin, StringComparison.Ordinal)..]);
        Assert.Contains("default_subagent_reasoning_effort = \"none\"", applied);
        Assert.True(inspection.ModelFollowsMain);
        Assert.False(inspection.ReasoningFollowsMain);
        Assert.Null(inspection.ManagedModelSlug);
        Assert.Equal("none", inspection.ManagedReasoningEffort);
        Assert.Equal(RealisticConfigWithAgents, CodexSubagentConfigEditor.Restore(applied));
    }

    [Fact]
    public void Three_modes_round_trip_without_replacing_restore_metadata()
    {
        var allFollow = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents,
            new CodexSubagentTarget(FollowMainAgent: true, ModelFollowsMain: true, ReasoningFollowsMain: true));
        var modelFollows = CodexSubagentConfigEditor.Apply(allFollow,
            new CodexSubagentTarget(FollowMainAgent: false, ReasoningEffort: "max",
                ModelFollowsMain: true, ReasoningFollowsMain: false));
        var custom = CodexSubagentConfigEditor.Apply(modelFollows,
            new CodexSubagentTarget(FollowMainAgent: false, ModelSlug: "gpt-6-luna", ReasoningEffort: "medium",
                ModelFollowsMain: false, ReasoningFollowsMain: false));

        var allFollowInspection = CodexSubagentConfigEditor.Inspect(allFollow);
        Assert.True(allFollowInspection.ModelFollowsMain);
        Assert.True(allFollowInspection.ReasoningFollowsMain);
        var inheritedModelInspection = CodexSubagentConfigEditor.Inspect(modelFollows);
        Assert.True(inheritedModelInspection.ModelFollowsMain);
        Assert.False(inheritedModelInspection.ReasoningFollowsMain);
        var customInspection = CodexSubagentConfigEditor.Inspect(custom);
        Assert.False(customInspection.ModelFollowsMain);
        Assert.False(customInspection.ReasoningFollowsMain);
        Assert.Equal(RealisticConfigWithAgents, CodexSubagentConfigEditor.Restore(custom));
    }

    [Fact]
    public void Three_modes_emit_exact_inheritance_shape_and_restore_original()
    {
        var followAll = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents,
            new CodexSubagentTarget(FollowMainAgent: true,
                ModelFollowsMain: true, ReasoningFollowsMain: true));
        var followModel = CodexSubagentConfigEditor.Apply(followAll,
            new CodexSubagentTarget(FollowMainAgent: false, ReasoningEffort: "ultra",
                ModelFollowsMain: true, ReasoningFollowsMain: false));
        var custom = CodexSubagentConfigEditor.Apply(followModel,
            new CodexSubagentTarget(FollowMainAgent: false, ModelSlug: "gpt-6-sol", ReasoningEffort: "minimal",
                ModelFollowsMain: false, ReasoningFollowsMain: false));

        var all = CodexSubagentConfigEditor.Inspect(followAll);
        Assert.True(all.ModelFollowsMain);
        Assert.True(all.ReasoningFollowsMain);
        Assert.Null(all.ManagedModelSlug);
        Assert.Null(all.ManagedReasoningEffort);

        var inheritedModel = CodexSubagentConfigEditor.Inspect(followModel);
        Assert.True(inheritedModel.ModelFollowsMain);
        Assert.False(inheritedModel.ReasoningFollowsMain);
        Assert.Null(inheritedModel.ManagedModelSlug);
        Assert.Equal("ultra", inheritedModel.ManagedReasoningEffort);

        var customInspection = CodexSubagentConfigEditor.Inspect(custom);
        Assert.False(customInspection.ModelFollowsMain);
        Assert.False(customInspection.ReasoningFollowsMain);
        Assert.Equal("gpt-6-sol", customInspection.ManagedModelSlug);
        Assert.Equal("minimal", customInspection.ManagedReasoningEffort);
        Assert.Equal(RealisticConfigWithAgents, CodexSubagentConfigEditor.Restore(custom));
    }

    [Fact]
    public void Apply_throws_when_duplicate_keys_inside_agents_exist()
    {
        const string duplicateKeys = """
            [agents]
            default_subagent_model = "gpt-6-luna"
            default_subagent_model = "gpt-6-sol"
            """;

        var target = new CodexSubagentTarget(FollowMainAgent: true);
        Assert.Throws<InvalidOperationException>(() => CodexSubagentConfigEditor.Apply(duplicateKeys, target));
    }

    [Fact]
    public void Inspect_returns_invalid_when_metadata_base64_is_corrupt()
    {
        var target = new CodexSubagentTarget(FollowMainAgent: true);
        var applied = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target);
        var corrupted = applied.Replace(
            CodexSubagentConfigEditor.PreviousPrefix,
            CodexSubagentConfigEditor.PreviousPrefix + "NOT_VALID_BASE64!#%",
            StringComparison.Ordinal);

        var inspection = CodexSubagentConfigEditor.Inspect(corrupted);
        Assert.Equal(CodexSubagentConfigStatus.Invalid, inspection.Status);
    }

    [Fact]
    public void Apply_with_native_model_slug_updates_restore_target_when_reapplied()
    {
        var target1 = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "gateway-model",
            ReasoningEffort: "high");

        var applied1 = CodexSubagentConfigEditor.Apply(RealisticConfigWithAgents, target1);
        Assert.Equal("gpt-6-luna", CodexSubagentConfigEditor.Inspect(applied1).PriorModel);

        var target2 = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "gateway-model",
            ReasoningEffort: "high",
            NativeModelSlug: "gpt-6-sol");

        var applied2 = CodexSubagentConfigEditor.Apply(applied1, target2);
        Assert.Equal("gpt-6-sol", CodexSubagentConfigEditor.Inspect(applied2).PriorModel);

        var restored = CodexSubagentConfigEditor.Restore(applied2);
        Assert.Contains("default_subagent_model = \"gpt-6-sol\"", restored);
    }

    [Fact]
    public void Apply_with_native_reasoning_effort_inserts_effort_slot_and_restores()
    {
        var configWithoutEffort = """
            [agents]
            max_concurrency = 4
            default_subagent_model = "gpt-6-luna"
            """;

        var target = new CodexSubagentTarget(
            FollowMainAgent: false,
            ModelSlug: "gateway-model",
            ReasoningEffort: "high",
            NativeModelSlug: "gpt-6-luna",
            NativeReasoningEffort: "medium");

        var applied = CodexSubagentConfigEditor.Apply(configWithoutEffort, target);
        var inspection = CodexSubagentConfigEditor.Inspect(applied);
        Assert.Equal("medium", inspection.PriorReasoningEffort);

        var restored = CodexSubagentConfigEditor.Restore(applied);
        Assert.Contains("default_subagent_reasoning_effort = \"medium\"", restored);
    }
}