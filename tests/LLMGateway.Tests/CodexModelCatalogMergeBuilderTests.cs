using System.Text.Json.Nodes;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexModelCatalogMergeBuilderTests
{
    [Fact]
    public void Build_preserves_native_hidden_auto_review_only_when_gateway_declares_it()
    {
        const string bundled = """
            {"models":[
              {"slug":"gpt-5.5","visibility":"list"},
              {"slug":"codex-auto-review","visibility":"hide","base_instructions":"NATIVE_REVIEW_INSTRUCTIONS","model_messages":{"instructions_template":"NATIVE_REVIEW_TEMPLATE"},"node_repl_auto_review_required":true}
            ]}
            """;
        const string gateway = """
            {"models":[{"slug":"gpt-5.5"},{"slug":"codex-auto-review","visibility":"hide","context_window":256000}]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray();
        var internalModel = output.Single(model => model!["slug"]!.GetValue<string>() == CodexInternalModels.AutoReview)!;
        Assert.Equal("hide", internalModel["visibility"]!.GetValue<string>());
        Assert.Equal("NATIVE_REVIEW_INSTRUCTIONS", internalModel["base_instructions"]!.GetValue<string>());
        Assert.Equal("NATIVE_REVIEW_TEMPLATE", internalModel["model_messages"]!["instructions_template"]!.GetValue<string>());
        Assert.True(internalModel["node_repl_auto_review_required"]!.GetValue<bool>());

        var withoutDeclaration = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(
            bundled, """{"models":[{"slug":"gpt-5.5"}]}"""))!["models"]!.AsArray();
        Assert.DoesNotContain(withoutDeclaration, model => model!["slug"]!.GetValue<string>() == CodexInternalModels.AutoReview);
    }

    [Fact]
    public void Build_keeps_explicit_gpt_6_luna_as_a_normal_selectable_model()
    {
        const string bundled = """{"models":[{"slug":"gpt-5.5"},{"slug":"gpt-6-luna","visibility":"list","base_instructions":"LUNA_NATIVE"}]}""";
        const string gateway = """{"models":[{"slug":"gpt-5.5"},{"slug":"gpt-6-luna","visibility":"list","context_window":256000}]}""";

        var models = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray();
        var luna = models.Single(model => model!["slug"]!.GetValue<string>() == "gpt-6-luna")!;
        Assert.Equal("list", luna["visibility"]!.GetValue<string>());
        Assert.Equal("LUNA_NATIVE", luna["base_instructions"]!.GetValue<string>());
        Assert.Equal(256_000, luna["context_window"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(128_000, 100_000, 128_000, 100_000)]
    [InlineData(372_000, 250_000, 272_000, 244_800)]
    public void Build_caps_native_hidden_auto_review_context_without_expanding_it(
        int declaredCap,
        int nativeCompactLimit,
        int expectedContext,
        int expectedCompactLimit)
    {
        var bundled = $$"""
            {"models":[{"slug":"gpt-5.5"},{"slug":"codex-auto-review","visibility":"hide","context_window":272000,"max_context_window":280000,"effective_context_window_percent":91,"auto_compact_token_limit":{{nativeCompactLimit}},"base_instructions":"NATIVE_REVIEW"}]}
            """;
        var gateway = $$"""
            {"models":[{"slug":"gpt-5.5"},{"slug":"codex-auto-review","visibility":"hide","unified_context_window_cap":{{declaredCap}}}]}
            """;

        var models = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray();
        var internalModel = models.Single(model => model!["slug"]!.GetValue<string>() == CodexInternalModels.AutoReview)!;
        Assert.Equal(expectedContext, internalModel["context_window"]!.GetValue<int>());
        Assert.Equal(expectedContext, internalModel["max_context_window"]!.GetValue<int>());
        Assert.Equal(expectedCompactLimit, internalModel["auto_compact_token_limit"]!.GetValue<long>());
        Assert.Equal(91, internalModel["effective_context_window_percent"]!.GetValue<int>());
        Assert.Equal("NATIVE_REVIEW", internalModel["base_instructions"]!.GetValue<string>());
        Assert.Null(internalModel[CodexInternalModels.UnifiedContextWindowCapProperty]);
    }

    [Fact]
    public void Build_leaves_native_hidden_auto_review_context_unchanged_when_unified_cap_is_disabled()
    {
        const string bundled = """{"models":[{"slug":"gpt-5.5"},{"slug":"codex-auto-review","visibility":"hide","context_window":272000,"max_context_window":272000,"auto_compact_token_limit":244800}]}""";
        const string gateway = """{"models":[{"slug":"gpt-5.5"},{"slug":"codex-auto-review","visibility":"hide"}]}""";

        var models = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray();
        var internalModel = models.Single(model => model!["slug"]!.GetValue<string>() == CodexInternalModels.AutoReview)!;
        Assert.Equal(272_000, internalModel["context_window"]!.GetValue<int>());
        Assert.Equal(272_000, internalModel["max_context_window"]!.GetValue<int>());
        Assert.Equal(244_800, internalModel["auto_compact_token_limit"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("null", true)]
    [InlineData("\"false\"", true)]
    [InlineData("0", true)]
    public void Routed_repl_requires_an_explicit_boolean_declaration(string declaration, bool disabled)
    {
        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(
            """{"models":[{"slug":"gpt-5.5","node_repl_disabled":true}]}""",
            $$"""{"models":[{"slug":"third-party","node_repl_disabled":{{declaration}},"input_modalities":["text"]}]}"""))!;
        Assert.Equal(disabled, output["models"]![0]!["node_repl_disabled"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Repl_declarations_preserve_native_policy_and_template_review_requirement(bool reviewRequired)
    {
        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(
            $$"""{"models":[{"slug":"gpt-5.5","node_repl_disabled":false,"node_repl_auto_review_required":{{reviewRequired.ToString().ToLowerInvariant()}}}]}""",
            """{"models":[{"slug":"gpt-5.5","node_repl_disabled":true,"node_repl_auto_review_required":false},{"slug":"third-party","node_repl_disabled":false,"node_repl_auto_review_required":false}]}"""))!;
        var models = output["models"]!.AsArray();
        Assert.All(models, model => Assert.False(model!["node_repl_disabled"]!.GetValue<bool>()));
        Assert.All(models, model => Assert.Equal(reviewRequired, model!["node_repl_auto_review_required"]!.GetValue<bool>()));
    }

    [Theory]
    [InlineData(1_024_000, 900_000, 128_000)]
    [InlineData(128_000, 110_000, 1_024_000)]
    public void Build_replaces_native_context_and_resolves_compact_threshold_from_gateway_window(
        int nativeContextWindow,
        int nativeAutoCompactTokenLimit,
        int gatewayContextWindow)
    {
        var bundled = $$"""
            {"models":[{
              "slug":"gpt-5.5",
              "context_window":{{nativeContextWindow}},
              "max_context_window":{{nativeContextWindow}},
              "effective_context_window_percent":95,
              "auto_compact_token_limit":{{nativeAutoCompactTokenLimit}}
            }]}
            """;
        var gateway = $$"""
            {"models":[{
              "slug":"gpt-5.5",
              "context_window":{{gatewayContextWindow}},
              "max_context_window":{{gatewayContextWindow}}
            }]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var model = Assert.Single(output["models"]!.AsArray())!.AsObject();

        Assert.Equal(gatewayContextWindow, model["context_window"]!.GetValue<int>());
        Assert.Equal(gatewayContextWindow, model["max_context_window"]!.GetValue<int>());
        Assert.Equal(95, model["effective_context_window_percent"]!.GetValue<int>());
        Assert.Equal((long)gatewayContextWindow * 9 / 10, model["auto_compact_token_limit"]!.GetValue<long>());
    }

    [Fact]
    public void Build_strips_multi_agent_v2_metadata_from_retained_native_models()
    {
        var bundled = """
            {"models":[{
              "slug":"gpt-6.1-sol",
              "multi_agent_version":"v2",
              "multi_agent_reasoning_effort":"xhigh"
            }]}
            """;
        var gateway = """
            {"models":[{
              "slug":"gpt-6.1-sol"
            }]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var model = Assert.Single(output["models"]!.AsArray())!.AsObject();

        Assert.False(model.ContainsKey("multi_agent_version"));
        Assert.False(model.ContainsKey("multi_agent_reasoning_effort"));
    }

    [Fact]
    public void Build_preserves_only_exposed_native_entries_and_adds_exact_gateway_routing_slugs()
    {
        const string bundled = """
            {
              "catalog_revision": "fixture-revision",
              "models": [
                {
                  "slug": "gpt-5.5",
                  "display_name": "Native 5.5",
                  "description": "Native row sentinel description",
                  "default_reasoning_level": "medium",
                  "supported_reasoning_levels": [{"effort":"low","description":"Low"}],
                  "shell_type": "unified_exec",
                  "visibility": "list",
                  "supported_in_api": true,
                  "priority": 1,
                  "model_messages": {"instructions":"SENTINEL_MODEL_MESSAGES"},
                  "base_instructions": "SENTINEL_BASE_INSTRUCTIONS",
                  "context_window": 128000,
                  "service_tiers": [{"id":"priority"}],
                  "additional_speed_tiers": ["fast"],
                  "supports_image_detail_original": true,
                  "supports_search_tool": true,
                  "use_responses_lite": true,
                  "input_modalities": ["text","image"],
                  "vendor_future_field": {"kept":true}
                },
                {
                  "slug": "gpt-6-astra",
                  "display_name": "Unexposed native",
                  "model_messages": {"instructions":"DO_NOT_COPY_ASTRA"},
                  "tool_mode": "code_mode_only",
                  "multi_agent_version": "v2",
                  "multi_agent_reasoning_effort": "xhigh"
                }
              ]
            }
            """;

        const string gateway = """
            {
              "models": [
                {
                  "slug":"gpt-5.5",
                  "display_name":"Gateway native slug",
                  "description":"Gateway description",
                  "default_reasoning_level":"low",
                  "supported_reasoning_levels":[{"effort":"low","description":"Low"}],
                  "context_window":64000,
                  "max_context_window":64000,
                  "shell_type":"shell_command",
                  "visibility":"list",
                  "supported_in_api":true,
                  "priority":0,
                  "support_verbosity":false,
                  "input_modalities":["text"]
                },
                {
                  "slug":"OpenCode Zen/gpt-5.6-luna",
                  "display_name":"Zen Luna",
                  "description":"Third-party routed model",
                  "default_reasoning_level":"high",
                  "supported_reasoning_levels":[{"effort":"medium","description":"Medium"},{"effort":"high","description":"High"}],
                  "shell_type":"shell_command",
                  "visibility":"list",
                  "supported_in_api":true,
                  "priority":4,
                  "availability_nux":null,
                  "upgrade":null,
                  "support_verbosity":false,
                  "default_verbosity":null,
                  "apply_patch_tool_type":null,
                  "truncation_policy":{"mode":"bytes","limit":10000},
                  "experimental_supported_tools":[],
                  "context_window":273000,
                  "max_context_window":273000,
                  "input_modalities":["text","image"]
                },
                {
                  "slug":"GPT OAuth/gpt-6-sol",
                  "display_name":"Gateway GPT Sol",
                  "description":"GPT through gateway",
                  "default_reasoning_level":"xhigh",
                  "supported_reasoning_levels":[{"effort":"high","description":"High"},{"effort":"xhigh","description":"Extra high"}],
                  "shell_type":"disabled",
                  "visibility":"list",
                  "supported_in_api":true,
                  "priority":5,
                  "support_verbosity":false,
                  "input_modalities":["text"]
                }
              ]
            }
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var models = output["models"]!.AsArray();

        Assert.Equal("fixture-revision", output["catalog_revision"]!.GetValue<string>());
        Assert.Equal(new[] { "gpt-5.5", "OpenCode Zen/gpt-5.6-luna", "GPT OAuth/gpt-6-sol" },
            models.Select(static model => model!["slug"]!.GetValue<string>()));

        var nativeOutput = models[0]!.AsObject();
        Assert.Equal("Native 5.5", nativeOutput["display_name"]!.GetValue<string>());
        Assert.Equal("low", nativeOutput["default_reasoning_level"]!.GetValue<string>());
        Assert.Equal(new[] { "low" }, nativeOutput["supported_reasoning_levels"]!.AsArray()
            .Select(static level => level!["effort"]!.GetValue<string>()));
        Assert.Equal(new[] { "text" }, nativeOutput["input_modalities"]!.AsArray()
            .Select(static modality => modality!.GetValue<string>()));
        Assert.Equal("SENTINEL_MODEL_MESSAGES", nativeOutput["model_messages"]!["instructions"]!.GetValue<string>());
        Assert.Equal("SENTINEL_BASE_INSTRUCTIONS", nativeOutput["base_instructions"]!.GetValue<string>());
        Assert.Equal(64000, nativeOutput["context_window"]!.GetValue<int>());
        Assert.Equal(64000, nativeOutput["max_context_window"]!.GetValue<int>());
        Assert.True(nativeOutput["vendor_future_field"]!["kept"]!.GetValue<bool>());

        var routed = models[1]!.AsObject();
        Assert.Equal("OpenCode Zen/gpt-5.6-luna", routed["slug"]!.GetValue<string>());
        Assert.Equal("Zen Luna", routed["display_name"]!.GetValue<string>());
        Assert.Equal("Third-party routed model", routed["description"]!.GetValue<string>());
        Assert.Equal("high", routed["default_reasoning_level"]!.GetValue<string>());
        Assert.Equal(new[] { "medium", "high" }, routed["supported_reasoning_levels"]!.AsArray()
            .Select(static level => level!["effort"]!.GetValue<string>()));
        Assert.Equal(new[] { "text", "image" }, routed["input_modalities"]!.AsArray()
            .Select(static modality => modality!.GetValue<string>()));
        Assert.Equal("shell_command", routed["shell_type"]!.GetValue<string>());
        Assert.Equal(4, routed["priority"]!.GetValue<int>());
        Assert.Equal("SENTINEL_MODEL_MESSAGES", routed["model_messages"]!["instructions"]!.GetValue<string>());
        Assert.Equal("SENTINEL_BASE_INSTRUCTIONS", routed["base_instructions"]!.GetValue<string>());
        Assert.True(routed["vendor_future_field"]!["kept"]!.GetValue<bool>());
        Assert.Equal(273000, routed["context_window"]!.GetValue<int>());
        Assert.Equal(273000, routed["max_context_window"]!.GetValue<int>());
        Assert.Equal(95, routed["effective_context_window_percent"]!.GetValue<int>());
        Assert.Equal(245700, routed["auto_compact_token_limit"]!.GetValue<long>());
        Assert.Empty(routed["service_tiers"]!.AsArray());
        Assert.Empty(routed["additional_speed_tiers"]!.AsArray());
        Assert.False(routed["supports_image_detail_original"]!.GetValue<bool>());
        Assert.False(routed["supports_search_tool"]!.GetValue<bool>());
        Assert.False(routed["use_responses_lite"]!.GetValue<bool>());
        Assert.True(routed["node_repl_disabled"]!.GetValue<bool>());
        Assert.False(routed.ContainsKey("tool_mode"));
        Assert.False(routed.ContainsKey("multi_agent_version"));
        Assert.False(routed.ContainsKey("multi_agent_reasoning_effort"));
        Assert.False(routed.ToJsonString().Contains("DO_NOT_COPY_ASTRA", StringComparison.Ordinal));

        var gatewayGpt = models[2]!.AsObject();
        Assert.Equal("GPT OAuth/gpt-6-sol", gatewayGpt["slug"]!.GetValue<string>());
        Assert.Equal("Gateway GPT Sol", gatewayGpt["display_name"]!.GetValue<string>());
        Assert.Equal(new[] { "text" }, gatewayGpt["input_modalities"]!.AsArray()
            .Select(static modality => modality!.GetValue<string>()));
    }

    [Fact]
    public void Build_preserves_gateway_declared_fast_tiers_for_routed_models()
    {
        const string bundled = """
            {"models":[{"slug":"gpt-5.5","additional_speed_tiers":["fast"],"service_tiers":[{"id":"priority"}],"model_messages":{"instructions":"BASE"}}]}
            """;
        const string gateway = """
            {"models":[
              {"slug":"gpt-6.1-sol","display_name":"GPT-6.1 Sol","additional_speed_tiers":["fast"],"service_tiers":[{"id":"priority","name":"Fast","description":"Fast mode"}]},
              {"slug":"third-party","display_name":"Third Party","additional_speed_tiers":[],"service_tiers":[]}
            ]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var models = output["models"]!.AsArray();
        var sol = models.Single(model => model!["slug"]!.GetValue<string>() == "gpt-6.1-sol")!.AsObject();
        var thirdParty = models.Single(model => model!["slug"]!.GetValue<string>() == "third-party")!.AsObject();

        Assert.Equal(new[] { "fast" }, sol["additional_speed_tiers"]!.AsArray()
            .Select(static tier => tier!.GetValue<string>()));
        Assert.Equal("priority", Assert.Single(sol["service_tiers"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal("Fast", sol["service_tiers"]![0]!["name"]!.GetValue<string>());
        Assert.Empty(thirdParty["additional_speed_tiers"]!.AsArray());
        Assert.Empty(thirdParty["service_tiers"]!.AsArray());
    }

    [Fact]
    public void Build_applies_gateway_fast_tiers_to_native_rows_and_clears_explicitly_unsupported_tiers()
    {
        const string bundled = """
            {"models":[
              {"slug":"gpt-6.2-sol","display_name":"Native GPT-6.2","service_tiers":[],"additional_speed_tiers":[]},
              {"slug":"third-party","display_name":"Native Third Party","service_tiers":[{"id":"priority"}],"additional_speed_tiers":["fast"]}
            ]}
            """;
        const string gateway = """
            {"models":[
              {"slug":"gpt-6.2-sol","service_tiers":[{"id":"priority","name":"Fast","description":"Fast mode"}],"additional_speed_tiers":["fast"]},
              {"slug":"third-party","service_tiers":[],"additional_speed_tiers":[]}
            ]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]!.AsArray();
        var oauthModel = output.Single(model => model!["slug"]!.GetValue<string>() == "gpt-6.2-sol")!;
        var thirdPartyModel = output.Single(model => model!["slug"]!.GetValue<string>() == "third-party")!;

        Assert.Equal("priority", Assert.Single(oauthModel["service_tiers"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal(new[] { "fast" }, oauthModel["additional_speed_tiers"]!.AsArray()
            .Select(static tier => tier!.GetValue<string>()));
        Assert.Empty(thirdPartyModel["service_tiers"]!.AsArray());
        Assert.Empty(thirdPartyModel["additional_speed_tiers"]!.AsArray());
    }

    [Fact]
    public void Build_does_not_inherit_fast_tiers_from_the_template_when_gateway_omits_them()
    {
        const string bundled = """
            {"models":[{"slug":"gpt-5.5","additional_speed_tiers":["fast"],"service_tiers":[{"id":"priority"}],"model_messages":{"instructions":"BASE"}}]}
            """;
        const string gateway = """
            {"models":[{"slug":"third-party","display_name":"Third Party"}]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var routed = Assert.Single(output["models"]!.AsArray())!.AsObject();

        Assert.Empty(routed["additional_speed_tiers"]!.AsArray());
        Assert.Empty(routed["service_tiers"]!.AsArray());
    }

    [Fact]
    public void Build_uses_non_empty_gateway_base_instructions_for_routed_models()
    {
        const string bundled = """
            {"models":[{
              "slug":"gpt-5.5",
              "base_instructions":"BUNDLED_FULL_TEMPLATE",
              "model_messages":{"instructions_template":"BUNDLED_FULL_TEMPLATE"}
            }]}
            """;
        const string gateway = """
            {"models":[
              {"slug":"Antigravity OAuth/Gemini","base_instructions":"GATEWAY_COMPACT_TEMPLATE"},
              {"slug":"Other/Model","base_instructions":""}
            ]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var models = output["models"]!.AsArray();
        var antigravity = models[0]!.AsObject();
        var other = models[1]!.AsObject();

        Assert.Equal("GATEWAY_COMPACT_TEMPLATE", antigravity["base_instructions"]!.GetValue<string>());
        Assert.Equal("GATEWAY_COMPACT_TEMPLATE", antigravity["model_messages"]!["instructions_template"]!.GetValue<string>());
        Assert.Equal("BUNDLED_FULL_TEMPLATE", other["base_instructions"]!.GetValue<string>());
        Assert.Equal("BUNDLED_FULL_TEMPLATE", other["model_messages"]!["instructions_template"]!.GetValue<string>());
    }

    [Fact]
    public void Build_gives_a_native_row_the_reasoning_ladder_the_bundled_entry_is_missing()
    {
        // Codex 0.156.1 ships the GPT-6 rows with an empty reasoning ladder and
        // no default level, which suppresses its reasoning-effort picker. The
        // gateway declares both for the same slug, so the merged row adopts them
        // while keeping its native identity.
        const string bundled = """
            {
              "models": [
                {
                  "slug": "gpt-6-luna",
                  "display_name": "GPT-6 Luna",
                  "default_reasoning_level": null,
                  "supported_reasoning_levels": [],
                  "shell_type": "shell_command",
                  "visibility": "list",
                  "supported_in_api": true,
                  "priority": 0
                }
              ]
            }
            """;
        const string gateway = """
            {
              "models": [
                {
                  "slug": "gpt-6-luna",
                  "display_name": "gpt-6-luna",
                  "default_reasoning_level": "medium",
                  "supported_reasoning_levels": [
                    {"effort":"low","description":"low"},
                    {"effort":"medium","description":"medium"},
                    {"effort":"high","description":"high"},
                    {"effort":"xhigh","description":"xhigh"}
                  ],
                  "input_modalities": ["text","image"],
                  "shell_type": "shell_command",
                  "visibility": "list",
                  "supported_in_api": true,
                  "priority": 0
                }
              ]
            }
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var model = Assert.Single(output["models"]!.AsArray());

        Assert.Equal("GPT-6 Luna", model!["display_name"]!.GetValue<string>());
        Assert.Equal("medium", model["default_reasoning_level"]!.GetValue<string>());
        Assert.Equal(
            new[] { "low", "medium", "high", "xhigh" },
            model["supported_reasoning_levels"]!.AsArray().Select(static level => level!["effort"]!.GetValue<string>()));
        Assert.Equal(new[] { "text", "image" }, model["input_modalities"]!.AsArray()
            .Select(static modality => modality!.GetValue<string>()));
    }

    [Fact]
    public void Build_clears_native_reasoning_levels_when_the_gateway_declares_no_levels()
    {
        const string bundled = """
            {"models":[{"slug":"gpt-6-luna","display_name":"GPT-6 Luna","default_reasoning_level":"medium","supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"}]}]}
            """;
        const string gateway = """
            {"models":[{"slug":"gpt-6-luna","display_name":"gpt-6-luna","default_reasoning_level":null,"supported_reasoning_levels":[]}]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var model = Assert.Single(output["models"]!.AsArray());

        Assert.Equal("GPT-6 Luna", model!["display_name"]!.GetValue<string>());
        Assert.Empty(model["supported_reasoning_levels"]!.AsArray());
        Assert.False(model.AsObject().ContainsKey("default_reasoning_level"));
    }

    [Fact]
    public void Build_replaces_native_reasoning_levels_with_the_gateway_user_selected_subset()
    {
        const string bundled = """
            {"models":[{"slug":"gpt-6-luna","display_name":"GPT-6 Luna","default_reasoning_level":"medium","supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"xhigh"}]}]}
            """;
        const string gateway = """
            {"models":[{"slug":"gpt-6-luna","display_name":"gpt-6-luna","default_reasoning_level":"high","supported_reasoning_levels":[{"effort":"low","description":"low"},{"effort":"high","description":"high"}]}]}
            """;

        var output = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!.AsObject();
        var model = Assert.Single(output["models"]!.AsArray());

        Assert.Equal("GPT-6 Luna", model!["display_name"]!.GetValue<string>());
        Assert.Equal("high", model["default_reasoning_level"]!.GetValue<string>());
        Assert.Equal(new[] { "low", "high" }, model["supported_reasoning_levels"]!.AsArray()
            .Select(static level => level!["effort"]!.GetValue<string>()));
    }

    [Fact]
    public void Build_rejects_duplicate_slugs_in_either_source()
    {
        const string singleNative = """
            {"models":[{"slug":"gpt-5.5","model_messages":{"instructions":"SENTINEL"}}]}
            """;
        const string duplicateGateway = """
            {"models":[{"slug":"route-a"},{"slug":"route-a"}]}
            """;
        const string duplicateBundled = """
            {"models":[{"slug":"gpt-5.5"},{"slug":"gpt-5.5"}]}
            """;
        const string emptyGateway = """
            {"models":[]}
            """;

        Assert.Throws<ArgumentException>(() => CodexModelCatalogMergeBuilder.Build(singleNative, duplicateGateway));
        Assert.Throws<ArgumentException>(() => CodexModelCatalogMergeBuilder.Build(duplicateBundled, emptyGateway));
    }

    [Fact]
    public void Build_requires_complete_model_objects_and_a_safe_template()
    {
        const string missingSlug = """
            {"models":[{}]}
            """;
        const string noSafeTemplate = """
            {"models":[{"slug":"gpt-6-astra","tool_mode":"code_mode_only"}]}
            """;
        const string oneGatewayModel = """
            {"models":[{"slug":"route-a"}]}
            """;

        Assert.Throws<ArgumentException>(() => CodexModelCatalogMergeBuilder.Build(missingSlug, oneGatewayModel));
        Assert.Throws<ArgumentException>(() => CodexModelCatalogMergeBuilder.Build(noSafeTemplate, oneGatewayModel));
    }

    [Fact]
    public void Build_rejects_an_empty_gateway_catalog()
    {
        const string bundled = """{"models":[{"slug":"gpt-5.5"}]}""";
        const string gateway = """{"models":[]}""";

        Assert.Throws<ArgumentException>(() => CodexModelCatalogMergeBuilder.Build(bundled, gateway));
    }

    [Theory]
    [InlineData("statistics")]
    [InlineData("external")]
    public void Display_names_for_gateway_cards_survive_matching_native_models(string mode)
    {
        const string bundled = """{"models":[{"slug":"gpt-5.5","visibility":"list","display_name":"Native label"}]}""";
        var gateway = $$"""
            {"connection_mode":"{{mode}}","models":[{"slug":"gpt-5.5","display_name":"Gateway/ID","gateway_display_name":"Provider label","gateway_provider_name":"Provider A"}]}
            """;

        var model = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!["models"]![0]!;

        Assert.Equal("Provider label", model["gateway_display_name"]!.GetValue<string>());
        Assert.Equal("Provider A", model["gateway_provider_name"]!.GetValue<string>());
        Assert.Equal("Native label", model["display_name"]!.GetValue<string>());
        Assert.Equal("gpt-5.5", model["slug"]!.GetValue<string>());
    }

    [Fact]
    public void Build_does_not_require_a_clone_template_when_every_exposed_slug_is_native()
    {
        const string bundled = """
            {"models":[{"slug":"gpt-6-astra","tool_mode":"code_mode_only","native_marker":"SENTINEL"}]}
            """;
        const string gateway = """
            {"models":[{"slug":"gpt-6-astra"}]}
            """;

        var result = JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway))!;

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(bundled)!["models"]![0], result["models"]![0]));
    }
}
