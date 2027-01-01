using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class CodexModelCatalogEndpointTests : IAsyncLifetime
{
    [Fact]
    public async Task Catalog_keeps_explicit_gpt_6_luna_model_selectable()
    {
        var provider = new Provider("luna", "Luna", "http://127.0.0.1:1/v1");
        var model = new ProviderModel("luna-model", provider.Id, "gpt-6-luna",
            CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.Reasoning] = CapabilityState.Supported
            }));
        _catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("gpt-6-luna", "GPT 6 Luna", new DirectModelMapping(model.Id))]);

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(document.RootElement.GetProperty("models").EnumerateArray(),
            row => row.GetProperty("slug").GetString() == "gpt-6-luna");
    }

    [Fact]
    public async Task Catalog_excludes_acp_direct_models_and_acp_only_race_pools()
    {
        var acpProvider = new Provider("acp", "ACP", string.Empty, ProviderKind.AcpAgent);
        var ordinaryProvider = new Provider("ordinary", "Ordinary", "http://127.0.0.1:1/v1");
        var acpModel = new ProviderModel("acp-model", acpProvider.Id, "acp-upstream",
            CapabilityProfile.FromSupported(Capability.TextGeneration));
        var ordinaryModel = new ProviderModel("ordinary-model", ordinaryProvider.Id, "ordinary-upstream",
            CapabilityProfile.FromSupported(Capability.TextGeneration));
        _catalog.ReplaceAll([acpProvider, ordinaryProvider], [acpModel, ordinaryModel],
        [
            ExposedModel.Direct("acp-direct", "ACP direct", new DirectModelMapping(acpModel.Id)),
            ExposedModel.Race("acp-only-pool", "ACP only pool",
                new RaceModelConfig(new RaceModelMember(acpModel.Id))),
            ExposedModel.Direct("ordinary-direct", "Ordinary direct", new DirectModelMapping(ordinaryModel.Id))
        ]);

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slugs = document.RootElement.GetProperty("models").EnumerateArray()
            .Select(static row => row.GetProperty("slug").GetString())
            .ToArray();

        Assert.Contains("ordinary-direct", slugs);
        Assert.DoesNotContain("acp-direct", slugs);
        Assert.DoesNotContain("acp-only-pool", slugs);
    }

    [Fact]
    public async Task Race_catalog_ignores_acp_members_when_calculating_capabilities()
    {
        var acpProvider = new Provider("acp-race", "ACP", string.Empty, ProviderKind.AcpAgent);
        var ordinaryProvider = new Provider("ordinary-race", "Ordinary", "http://127.0.0.1:1/v1");
        var acpModel = new ProviderModel("acp-race-model", acpProvider.Id, "acp-upstream",
            CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.Vision] = CapabilityState.Unsupported,
                [Capability.ToolCalling] = CapabilityState.Unsupported,
                [Capability.Reasoning] = CapabilityState.Unsupported
            }), contextWindowTokens: 16_000);
        var ordinaryModel = new ProviderModel("ordinary-race-model", ordinaryProvider.Id, "ordinary-upstream",
            CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.Vision] = CapabilityState.Supported,
                [Capability.ToolCalling] = CapabilityState.Supported,
                [Capability.Reasoning] = CapabilityState.Supported
            }), reasoningEfforts: [ReasoningEffort.Low, ReasoningEffort.High], contextWindowTokens: 256_000);
        _catalog.ReplaceAll([acpProvider, ordinaryProvider], [acpModel, ordinaryModel],
        [
            ExposedModel.Race("mixed-acp-pool", "Mixed ACP pool", new RaceModelConfig(
                [new RaceModelMember(acpModel.Id), new RaceModelMember(ordinaryModel.Id, priority: 1)]))
        ]);

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var pool = document.RootElement.GetProperty("models").EnumerateArray()
            .Single(row => row.GetProperty("slug").GetString() == "mixed-acp-pool");

        Assert.Equal(256_000, pool.GetProperty("context_window").GetInt32());
        Assert.Equal("shell_command", pool.GetProperty("shell_type").GetString());
        Assert.False(pool.GetProperty("node_repl_disabled").GetBoolean());
        Assert.Equal(new[] { "text", "image" }, pool.GetProperty("input_modalities").EnumerateArray()
            .Select(static modality => modality.GetString()));
        Assert.Equal(new[] { "low", "high" }, pool.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(static level => level.GetProperty("effort").GetString()));
    }

    [Fact]
    public async Task Catalog_applies_saved_model_order_to_rows_and_priority_after_reload()
    {
        await SaveOrderedModelsAsync("order", "Order", ["order-alpha", "order-beta", "order-gamma"], 0);
        var repository = _app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var runtime = _app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await repository.SetAppSettingAsync(
            CodexModelSelectorOrder.SettingKey,
            CodexModelSelectorOrder.Serialize(
                [CodexModelIdAlias.ToStableSlug("order-exposed-2"), CodexModelIdAlias.ToStableSlug("order-exposed-0")]));
        await runtime.ReloadAsync();

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var models = document.RootElement.GetProperty("models").EnumerateArray().ToArray();

        var expectedSlugs = new[]
        {
            CodexModelIdAlias.ToStableSlug("order-exposed-2"),
            CodexModelIdAlias.ToStableSlug("order-exposed-0"),
            CodexModelIdAlias.ToStableSlug("order-exposed-1")
        };
        Assert.Equal(expectedSlugs, models.Take(3).Select(static model => model.GetProperty("slug").GetString()));
        Assert.Equal([0, 1, 2], models.Take(3).Select(static model => model.GetProperty("priority").GetInt32()));
    }

    [Fact]
    public async Task Catalog_clears_saved_order_after_runtime_reload()
    {
        await SaveOrderedModelsAsync("order-clear", "Order clear", ["clear-alpha", "clear-beta"], 100);
        var repository = _app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var runtime = _app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await repository.SetAppSettingAsync(CodexModelSelectorOrder.SettingKey, """["clear-beta","clear-alpha"]""");
        await runtime.ReloadAsync();
        await repository.SetAppSettingAsync(CodexModelSelectorOrder.SettingKey, "[]");
        await runtime.ReloadAsync();

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var slugs = document.RootElement.GetProperty("models").EnumerateArray()
            .Select(static model => model.GetProperty("slug").GetString()!)
            .Take(2)
            .ToArray();
        Assert.Equal(
            [CodexModelIdAlias.ToStableSlug("order-clear-exposed-0"), CodexModelIdAlias.ToStableSlug("order-clear-exposed-1")],
            slugs);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task Repl_is_declared_from_tool_capability_independently_of_vision(bool tools, bool vision, bool disabled)
    {
        var provider = new Provider("repl", "Repl", "http://127.0.0.1:1/v1");
        var model = new ProviderModel("repl-model", provider.Id, "upstream",
            CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.ToolCalling] = tools ? CapabilityState.Supported : CapabilityState.Unsupported,
                [Capability.Vision] = vision ? CapabilityState.Supported : CapabilityState.Unsupported
            }));
        _catalog.ReplaceAll([provider], [model],
            [ExposedModel.Direct("repl-direct", "Direct", new DirectModelMapping(model.Id)),
             ExposedModel.Race("repl-pool", "Pool", new RaceModelConfig(new RaceModelMember(model.Id)))]);
        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var models = document.RootElement.GetProperty("models").EnumerateArray()
            .Where(model => model.GetProperty("slug").GetString() is "repl-direct" or "repl-pool").ToArray();
        Assert.Equal(2, models.Length);
        foreach (var declared in models)
        {
            Assert.Equal(disabled, declared.GetProperty("node_repl_disabled").GetBoolean());
            Assert.Equal(vision, declared.GetProperty("input_modalities").EnumerateArray().Any(item => item.GetString() == "image"));
        }
        var merged = System.Text.Json.Nodes.JsonNode.Parse(CodexModelCatalogMergeBuilder.Build(
            """{"models":[{"slug":"gpt-5.5","node_repl_auto_review_required":true}]}""",
            document.RootElement.GetRawText()))!;
        Assert.All(merged["models"]!.AsArray(), model =>
            Assert.Equal(disabled, model!["node_repl_disabled"]!.GetValue<bool>()));
    }

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-codex-catalog-" + Guid.NewGuid().ToString("N"));
    private LocalAppDataDirectoryProvider _directories = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private GatewayCatalog _catalog = null!;

    public async Task InitializeAsync()
    {
        _directories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        var repository = new SqliteGatewayConfigurationRepository(_directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "catalog-test-key", "Codex catalog tests", LocalApiKey.ComputeSecretHash("sk-catalog-test"), true, DateTime.UtcNow, null));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _directories);
        await _app.StartAsync();
        // These fixtures explicitly control reloads and can seed only the in-memory catalog.
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        _catalog = _app.Services.GetRequiredService<GatewayCatalog>();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task Codex_catalog_is_authenticated_and_keeps_openai_models_contract_unchanged()
    {
        SetCatalog();

        using var unauthorizedCatalog = await _client.GetAsync("/v1/models/codex");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedCatalog.StatusCode);

        using var unauthorizedOpenAi = await _client.GetAsync("/v1/models");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedOpenAi.StatusCode);

        using var catalogRequest = CreateAuthorizedGet("/v1/models/codex");
        using var catalogResponse = await _client.SendAsync(catalogRequest);
        catalogResponse.EnsureSuccessStatusCode();
        using var catalogJson = JsonDocument.Parse(await catalogResponse.Content.ReadAsStringAsync());
        var models = catalogJson.RootElement.GetProperty("models").EnumerateArray().ToArray();

        Assert.Equal(
            new[]
            {
                CodexModelIdAlias.ToSlug("Friendly/Public ID"),
                "auto-race",
                CodexModelIdAlias.ToSlug("Enabled Provider/Friendly Name"),
                CodexModelIdAlias.ToSlug("Implicit Provider/Implicit Display"),
                "gpt-6.2-sol",
                "gpt-6-luna"
            },
            models.Select(static model => model.GetProperty("slug").GetString()));
        Assert.All(models, static model => Assert.True(model.GetProperty("supported_in_api").GetBoolean()));

        var declared = models[0];
        Assert.Equal(CodexModelIdAlias.ToSlug("Friendly/Public ID"), declared.GetProperty("slug").GetString());
        // Codex renders display_name verbatim, preserving the readable public ID
        // while the slug remains safe for request headers.
        Assert.Equal("Friendly/Public ID", declared.GetProperty("display_name").GetString());
        Assert.Equal("Friendly name", declared.GetProperty("gateway_display_name").GetString());
        Assert.Equal("Enabled Provider", declared.GetProperty("gateway_provider_name").GetString());
        Assert.Equal("low", declared.GetProperty("default_reasoning_level").GetString());
        Assert.Equal(new[] { "high", "low" }, declared.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(static level => level.GetProperty("effort").GetString()));
        Assert.Equal(new[] { "text", "image" }, declared.GetProperty("input_modalities").EnumerateArray()
            .Select(static modality => modality.GetString()));
        Assert.Equal("shell_command", declared.GetProperty("shell_type").GetString());
        Assert.Equal(128_000, declared.GetProperty("context_window").GetInt32());
        Assert.Equal(128_000, declared.GetProperty("max_context_window").GetInt32());
        Assert.Equal(95, declared.GetProperty("effective_context_window_percent").GetInt32());
        Assert.Equal(115_200, declared.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.Equal(string.Empty, declared.GetProperty("base_instructions").GetString());

        var implicitModel = models[3];
        Assert.Equal(new[] { "low", "high", "max" }, implicitModel.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(static level => level.GetProperty("effort").GetString()));
        Assert.Null(implicitModel.GetProperty("default_reasoning_level").GetString());
        Assert.Equal("shell_command", implicitModel.GetProperty("shell_type").GetString());
        Assert.Equal(ModelContextWindowTiers.DefaultTokenCount, implicitModel.GetProperty("context_window").GetInt32());
        Assert.Equal(ModelContextWindowTiers.DefaultTokenCount, implicitModel.GetProperty("max_context_window").GetInt32());
        Assert.Equal(95, implicitModel.GetProperty("effective_context_window_percent").GetInt32());
        Assert.Equal(ModelContextWindowTiers.DefaultTokenCount * 9 / 10,
            implicitModel.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.Equal(new[] { "text", "image" }, implicitModel.GetProperty("input_modalities").EnumerateArray()
            .Select(static modality => modality.GetString()));

        var oauthModel = models[5];
        Assert.Equal("gpt-6-luna", oauthModel.GetProperty("slug").GetString());
        Assert.Equal("gpt-6-luna", oauthModel.GetProperty("display_name").GetString());
        Assert.Equal(new[] { "low", "medium", "high", "xhigh", "max" }, oauthModel.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(static level => level.GetProperty("effort").GetString()));
        Assert.Null(oauthModel.GetProperty("default_reasoning_level").GetString());

        using var openAiRequest = CreateAuthorizedGet("/v1/models");
        using var openAiResponse = await _client.SendAsync(openAiRequest);
        openAiResponse.EnsureSuccessStatusCode();
        using var openAiJson = JsonDocument.Parse(await openAiResponse.Content.ReadAsStringAsync());
        Assert.Equal("list", openAiJson.RootElement.GetProperty("object").GetString());
        Assert.Equal(
            new[]
            {
                "Friendly/Public ID", "disabled-mapping", "disabled-provider-model", "disabled-model",
                "no-text-model", "auto-race", "Enabled Provider/Friendly Name", "Enabled Provider/No-Text-Model",
                "Implicit Provider/Implicit Display", "GPT OAuth/Gpt-6.2-Sol", "GPT OAuth/Gpt-6-Luna"
            },
            openAiJson.RootElement.GetProperty("data").EnumerateArray().Select(static model => model.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Codex_catalog_uses_ascii_slug_for_unicode_public_id_and_keeps_original_display_name()
    {
        const string publicId = "商汤日日新/DeepSeek-V4-Flash";
        var provider = new Provider("sensenova", "商汤日日新", "http://127.0.0.1:1/v1");
        var model = new ProviderModel(
            "deepseek-model",
            provider.Id,
            "deepseek-v4-flash",
            displayName: "DeepSeek-V4-Flash",
            contextWindowTokens: 256_000);
        _catalog.ReplaceAll(
            [provider],
            [model],
            [ExposedModel.Direct(publicId, "DeepSeek-V4-Flash", new DirectModelMapping(model.Id))]);

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var entry = document.RootElement.GetProperty("models").EnumerateArray()
            .Single(modelEntry => modelEntry.GetProperty("slug").GetString() == CodexModelIdAlias.ToSlug(publicId));
        var slug = entry.GetProperty("slug").GetString()!;

        Assert.Equal(CodexModelIdAlias.ToSlug(publicId), slug);
        Assert.All(slug, static character => Assert.InRange(character, (char)0x21, (char)0x7e));
        Assert.Equal(publicId, entry.GetProperty("display_name").GetString());
        Assert.Equal(model.Id, _catalog.FindEnabledByPublicModelId(slug)!.DirectMapping!.ProviderModelId);
        Assert.Equal(model.Id, _catalog.FindEnabledByPublicModelId(publicId)!.DirectMapping!.ProviderModelId);

        using var routeRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { model = slug, input = "probe" }), System.Text.Encoding.UTF8, "application/json")
        };
        routeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-catalog-test");
        using var routeResponse = await _client.SendAsync(routeRequest);
        var routeBody = await routeResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("model_not_found", routeBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unconfigured_capabilities_publish_the_same_defaults_as_the_model_editor()
    {
        SetCatalog();

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var model = document.RootElement.GetProperty("models").EnumerateArray()
            .Single(static model => model.GetProperty("slug").GetString() == CodexModelIdAlias.ToSlug("Implicit Provider/Implicit Display"));

        Assert.Equal(new[] { "low", "high", "max" }, model.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(static level => level.GetProperty("effort").GetString()));
        Assert.Null(model.GetProperty("default_reasoning_level").GetString());
        Assert.Equal(new[] { "text", "image" }, model.GetProperty("input_modalities").EnumerateArray()
            .Select(static modality => modality.GetString()));
    }

    [Fact]
    public async Task Explicit_reasoning_efforts_omit_removed_tiers_and_preserve_valid_default()
    {
        SetCatalog();

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var model = document.RootElement.GetProperty("models").EnumerateArray()
            .Single(static model => model.GetProperty("slug").GetString() == CodexModelIdAlias.ToSlug("Friendly/Public ID"));

        Assert.Equal("low", model.GetProperty("default_reasoning_level").GetString());
        Assert.Equal(new[] { "high", "low" }, model.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(static level => level.GetProperty("effort").GetString()));
    }

    [Fact]
    public async Task Codex_oauth_models_advertise_fast_mode_and_all_reasoning_efforts()
    {
        SetCatalog();

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var models = document.RootElement.GetProperty("models").EnumerateArray().ToArray();

        var luna = models.Single(model => model.GetProperty("slug").GetString() == "gpt-6-luna");
        Assert.Equal("priority", Assert.Single(luna.GetProperty("service_tiers").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(new[] { "fast" }, luna.GetProperty("additional_speed_tiers").EnumerateArray()
            .Select(static tier => tier.GetString()));

        var unlistedOAuthModel = models.Single(model => model.GetProperty("slug").GetString() == "gpt-6.2-sol");
        Assert.Equal("priority", Assert.Single(unlistedOAuthModel.GetProperty("service_tiers").EnumerateArray())
            .GetProperty("id").GetString());
        Assert.Equal(new[] { "fast" }, unlistedOAuthModel.GetProperty("additional_speed_tiers").EnumerateArray()
            .Select(static tier => tier.GetString()));
        Assert.Equal(
            new[] { "low", "medium", "high", "xhigh", "max" },
            unlistedOAuthModel.GetProperty("supported_reasoning_levels").EnumerateArray()
                .Select(static level => level.GetProperty("effort").GetString()));

        var thirdParty = models.Single(model => model.GetProperty("slug").GetString() == CodexModelIdAlias.ToSlug("Friendly/Public ID"));
        Assert.Empty(thirdParty.GetProperty("service_tiers").EnumerateArray());
        Assert.Empty(thirdParty.GetProperty("additional_speed_tiers").EnumerateArray());
    }

    [Fact]
    public async Task Race_pool_advertises_fast_mode_when_an_oauth_member_has_it_enabled()
    {
        var oauthProvider = new Provider("oauth-fast-race", "OpenAI OAuth", string.Empty, ProviderKind.CodexOAuth);
        var firstParty = new ProviderModel(
            "oauth-fast-race-model",
            oauthProvider.Id,
            "gpt-6.2-sol",
            CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Reasoning),
            reasoningEfforts: [ReasoningEffort.High],
            useFastMode: true);
        _catalog.ReplaceAll(
            [oauthProvider],
            [firstParty],
            [ExposedModel.Race("oauth-fast-race", "OpenAI Race",
                new RaceModelConfig([new RaceModelMember(firstParty.Id)], defaultReasoningEffort: ReasoningEffort.High))]);

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var race = document.RootElement.GetProperty("models").EnumerateArray()
            .Single(model => model.GetProperty("slug").GetString() == "oauth-fast-race");

        Assert.Equal("high", race.GetProperty("default_reasoning_level").GetString());
        Assert.Equal("priority", Assert.Single(race.GetProperty("service_tiers").EnumerateArray())
            .GetProperty("id").GetString());
        Assert.Equal(new[] { "fast" }, race.GetProperty("additional_speed_tiers").EnumerateArray()
            .Select(static tier => tier.GetString()));

        var regularModel = new ProviderModel(
            "oauth-regular-race-model",
            oauthProvider.Id,
            "gpt-6.2-sol-regular",
            CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Reasoning),
            reasoningEfforts: [ReasoningEffort.High]);
        _catalog.ReplaceAll(
            [oauthProvider],
            [regularModel],
            [ExposedModel.Race("oauth-regular-race", "OpenAI Regular Race",
                new RaceModelConfig([new RaceModelMember(regularModel.Id)], defaultReasoningEffort: ReasoningEffort.Max))]);

        using var regularResponse = await SendCodexCatalogRequestAsync();
        using var regularDocument = JsonDocument.Parse(await regularResponse.Content.ReadAsStringAsync());
        var regularRace = regularDocument.RootElement.GetProperty("models").EnumerateArray()
            .Single(model => model.GetProperty("slug").GetString() == "oauth-regular-race");
        Assert.Null(regularRace.GetProperty("default_reasoning_level").GetString());
        Assert.Empty(regularRace.GetProperty("service_tiers").EnumerateArray());
        Assert.Empty(regularRace.GetProperty("additional_speed_tiers").EnumerateArray());
    }

    [Fact]
    public async Task Antigravity_fast_mode_declares_a_speed_tier_for_codex()
    {
        var provider = new Provider("antigravity-fast", "Google OAuth", string.Empty, ProviderKind.AntigravityOAuth);
        var fastModel = new ProviderModel("antigravity-fast-model", provider.Id, "gemini-fast", useFastMode: true,
            displayName: "Gemini Fast");
        var regularModel = new ProviderModel("antigravity-regular-model", provider.Id, "gemini-regular",
            displayName: "Gemini Regular");
        _catalog.ReplaceAll(
            [provider],
            [fastModel, regularModel],
            [
                ExposedModel.Direct("Google OAuth/Gemini Fast", "Gemini Fast", new DirectModelMapping(fastModel.Id)),
                ExposedModel.Direct("Google OAuth/Gemini Regular", "Gemini Regular", new DirectModelMapping(regularModel.Id))
            ]);

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var models = document.RootElement.GetProperty("models").EnumerateArray().ToArray();
        var fast = models.Single(model => model.GetProperty("slug").GetString() == CodexModelIdAlias.ToSlug("Google OAuth/Gemini Fast"));
        var regular = models.Single(model => model.GetProperty("slug").GetString() == CodexModelIdAlias.ToSlug("Google OAuth/Gemini Regular"));

        Assert.Equal("priority", Assert.Single(fast.GetProperty("service_tiers").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(new[] { "fast" }, fast.GetProperty("additional_speed_tiers").EnumerateArray().Select(static tier => tier.GetString()));
        Assert.Empty(regular.GetProperty("service_tiers").EnumerateArray());
        Assert.Empty(regular.GetProperty("additional_speed_tiers").EnumerateArray());
    }

    [Fact]
    public async Task Catalog_slugs_resolve_to_direct_and_race_routes_accepted_by_responses()
    {
        SetCatalog();

        using var request = CreateAuthorizedGet("/v1/models/codex");
        using var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slugs = document.RootElement.GetProperty("models").EnumerateArray()
            .Select(static model => model.GetProperty("slug").GetString()!)
            .ToArray();

        Assert.Contains("auto-race", slugs);
        Assert.All(slugs, slug => Assert.NotNull(_catalog.FindEnabledByPublicModelId(slug)));

        foreach (var slug in slugs)
        {
            using var responseRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { model = slug, input = "test" }), System.Text.Encoding.UTF8, "application/json")
            };
            responseRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-catalog-test");
            using var responseResult = await _client.SendAsync(responseRequest);
            var responseBody = await responseResult.Content.ReadAsStringAsync();

            Assert.DoesNotContain("model_not_found", responseBody, StringComparison.Ordinal);
            Assert.DoesNotContain("responses_race_not_supported", responseBody, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Codex_catalog_uses_antigravity_model_editor_context_and_capability_declarations()
    {
        var provider = new Provider("antigravity", "Antigravity OAuth", string.Empty, ProviderKind.AntigravityOAuth);
        var model = new ProviderModel(
            "antigravity-model",
            provider.Id,
            "gemini-3-pro",
            CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.ToolCalling] = CapabilityState.Supported,
                [Capability.Vision] = CapabilityState.Supported,
                [Capability.Reasoning] = CapabilityState.Supported
            }),
            displayName: "Gemini 3 Pro",
            reasoningEfforts: [ReasoningEffort.Low, ReasoningEffort.High],
            defaultReasoningEffort: ReasoningEffort.High,
            contextWindowTokens: 512_000);
        _catalog.ReplaceAll(
            [provider],
            [model],
            [ExposedModel.Direct("Antigravity OAuth/Gemini 3 Pro", "Gemini 3 Pro", new DirectModelMapping(model.Id))]);

        using var response = await SendCodexCatalogRequestAsync();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var declared = document.RootElement.GetProperty("models").EnumerateArray()
            .Single(static entry => entry.GetProperty("slug").GetString() == CodexModelIdAlias.ToSlug("Antigravity OAuth/Gemini 3 Pro"));

        Assert.Equal(CodexModelIdAlias.ToSlug("Antigravity OAuth/Gemini 3 Pro"), declared.GetProperty("slug").GetString());
        Assert.Equal(512_000, declared.GetProperty("context_window").GetInt32());
        Assert.Equal(512_000, declared.GetProperty("max_context_window").GetInt32());
        Assert.Equal(460_800, declared.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.Equal("high", declared.GetProperty("default_reasoning_level").GetString());
        Assert.Equal(new[] { "low", "high" }, declared.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(static level => level.GetProperty("effort").GetString()));
        Assert.Equal(new[] { "text", "image" }, declared.GetProperty("input_modalities").EnumerateArray()
            .Select(static modality => modality.GetString()));
        Assert.Equal("shell_command", declared.GetProperty("shell_type").GetString());
        var instructions = declared.GetProperty("base_instructions").GetString();
        Assert.NotNull(instructions);
        Assert.Contains("software engineering assistant", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("based on GPT-5", instructions, StringComparison.Ordinal);
        Assert.True(instructions.Length < 2_000);
    }

    [Fact]
    public async Task Race_catalog_uses_shared_capabilities_and_smallest_member_context()
    {
        var provider = new Provider("pool-provider", "Pool Provider", "http://127.0.0.1:1/v1");
        var primary = new ProviderModel("primary", provider.Id, "fast", CapabilityProfile.FromStates(
            new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.Vision] = CapabilityState.Supported,
                [Capability.ToolCalling] = CapabilityState.Supported,
                [Capability.Reasoning] = CapabilityState.Supported
            }), reasoningEfforts: [ReasoningEffort.Low, ReasoningEffort.High], contextWindowTokens: 256_000);
        var fallback = new ProviderModel("fallback", provider.Id, "stable", CapabilityProfile.FromStates(
            new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.Vision] = CapabilityState.Unsupported,
                [Capability.ToolCalling] = CapabilityState.Unsupported,
                [Capability.Reasoning] = CapabilityState.Supported
            }), reasoningEfforts: [ReasoningEffort.High], contextWindowTokens: 128_000);
        _catalog.ReplaceAll([provider], [primary, fallback],
            [ExposedModel.Race("mixed-pool", "Mixed pool", new RaceModelConfig(
                [new RaceModelMember(primary.Id), new RaceModelMember(fallback.Id, stage: RaceMemberStage.Fallback)]))]);

        using var response = await SendCodexCatalogRequestAsync();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var pool = json.RootElement.GetProperty("models").EnumerateArray()
            .Single(model => model.GetProperty("slug").GetString() == "mixed-pool");
        Assert.Equal(128_000, pool.GetProperty("context_window").GetInt32());
        Assert.Equal(95, pool.GetProperty("effective_context_window_percent").GetInt32());
        Assert.Equal(115_200, pool.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.Equal("disabled", pool.GetProperty("shell_type").GetString());
        Assert.True(pool.GetProperty("node_repl_disabled").GetBoolean());
        Assert.Equal(new[] { "text" }, pool.GetProperty("input_modalities").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(new[] { "high" }, pool.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(item => item.GetProperty("effort").GetString()));
    }

    [Fact]
    public async Task Persisted_race_pool_subagent_slug_matches_discovery_and_gateway_route()
    {
        var provider = new Provider("race-provider", "Provider", "http://127.0.0.1:1/v1");
        var member = new ProviderModel("race-member", provider.Id, "upstream-model");
        var exposed = ExposedModel.Race("Flash", "Flash pool",
            new RaceModelConfig(new RaceModelMember(member.Id)), stableId: "flash-id");
        _catalog.ReplaceAll([provider], [member], [exposed]);
        using var response = await SendCodexCatalogRequestAsync();
        var catalog = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(catalog);
        var row = json.RootElement.GetProperty("models")[0];
        var slug = row.GetProperty("slug").GetString();

        Assert.Equal(CodexModelIdAlias.ToCatalogSlug("Flash", "flash-id"), slug);
        Assert.Equal("llmgw_id_flash-id", slug);
        Assert.Equal("Flash pool", row.GetProperty("display_name").GetString());
        Assert.Same(exposed, _catalog.FindEnabledByPublicModelId(slug!));

        var legacy = CodexSubagentConfigEditor.Apply("", new CodexSubagentTarget(false, "Flash"));
        var connected = CodexUserConfigEditor.Apply(legacy, "catalog.json", 8317, "auth.ps1", catalog);
        Assert.Equal(slug, CodexSubagentConfigEditor.Inspect(connected).ManagedModelSlug);
    }

    [Fact]
    public async Task Runtime_reload_replaces_the_context_snapshot_and_keeps_the_saved_selection_when_disabled()
    {
        var repository = _app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var runtime = _app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        var original = runtime.CodexContextWindowSettings;
        Assert.Equal(new CodexContextWindowSettings(), original);

        await repository.SetAppSettingAsync(CodexContextWindowSettings.EnabledSettingKey, "true");
        await repository.SetAppSettingAsync(CodexContextWindowSettings.TokenCountSettingKey, "272000");
        Assert.Same(original, runtime.CodexContextWindowSettings);
        await runtime.ReloadAsync();
        var enabled = runtime.CodexContextWindowSettings;
        Assert.Equal(new CodexContextWindowSettings(true, 272_000), enabled);
        Assert.Equal(new CodexContextWindowSettings(), original);

        await repository.SetAppSettingAsync(CodexContextWindowSettings.EnabledSettingKey, "false");
        await runtime.ReloadAsync();
        Assert.Equal(new CodexContextWindowSettings(false, 272_000), runtime.CodexContextWindowSettings);
        Assert.Equal(new CodexContextWindowSettings(true, 272_000), enabled);

        await repository.SetAppSettingAsync(CodexContextWindowSettings.EnabledSettingKey, "True");
        await repository.SetAppSettingAsync(CodexContextWindowSettings.TokenCountSettingKey, "99999999999999");
        await runtime.ReloadAsync();
        Assert.Equal(new CodexContextWindowSettings(), runtime.CodexContextWindowSettings);
    }

    [Theory]
    [InlineData(false, 400_000)]
    [InlineData(true, 256_000)]
    [InlineData(true, 272_000)]
    [InlineData(true, 400_000)]
    [InlineData(true, 1_024_000)]
    public async Task Unified_context_declarations_cover_direct_race_and_oauth_without_mutating_model_metadata(bool enabled, int selected)
    {
        var repository = _app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        await repository.SetAppSettingAsync(CodexContextWindowSettings.EnabledSettingKey, enabled ? "true" : "false");
        await repository.SetAppSettingAsync(CodexContextWindowSettings.TokenCountSettingKey,
            selected.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();

        var direct = new Provider("context-direct", "Direct", "http://127.0.0.1:1/v1");
        var oauth = new Provider("context-oauth", "OAuth", string.Empty, ProviderKind.CodexOAuth);
        var antigravity = new Provider("context-antigravity", "Antigravity", string.Empty, ProviderKind.AntigravityOAuth);
        var small = new ProviderModel("context-small", direct.Id, "small", contextWindowTokens: 32_000);
        var large = new ProviderModel("context-large", direct.Id, "large", contextWindowTokens: 1_024_000);
        var secondary = new ProviderModel("context-secondary", direct.Id, "secondary", contextWindowTokens: 512_000);
        var native = new ProviderModel("context-native", oauth.Id, "gpt-6-luna", contextWindowTokens: 1_024_000);
        var gemini = new ProviderModel("context-gemini", antigravity.Id, "gemini-3-pro", contextWindowTokens: 512_000);
        var providerModels = new[] { small, large, secondary, native, gemini };
        _catalog.ReplaceAll([direct, oauth, antigravity], providerModels,
        [
            ExposedModel.Direct("small-route", "Small", new DirectModelMapping(small.Id)),
            ExposedModel.Direct("large-route", "Large", new DirectModelMapping(large.Id)),
            ExposedModel.Direct("gpt-6-luna", "Native", new DirectModelMapping(native.Id)),
            ExposedModel.Direct("gemini-route", "Gemini", new DirectModelMapping(gemini.Id)),
            ExposedModel.Race("context-pool", "Pool", new RaceModelConfig(
                [new RaceModelMember(large.Id), new RaceModelMember(secondary.Id, stage: RaceMemberStage.Fallback)]))
        ]);
        var actualBySlug = new Dictionary<string, int>
        {
            ["small-route"] = 32_000,
            ["large-route"] = 1_024_000,
            ["Direct/Small"] = 32_000,
            ["Direct/Large"] = 1_024_000,
            ["Direct/Secondary"] = 512_000,
            ["gpt-6-luna"] = 1_024_000,
            ["gemini-route"] = 512_000,
            ["Antigravity/Gemini-3-Pro"] = 512_000,
            ["context-pool"] = 512_000
        }.ToDictionary(pair => CodexModelIdAlias.ToSlug(pair.Key), static pair => pair.Value);

        using var response = await SendCodexCatalogRequestAsync();
        var gatewayJson = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(gatewayJson);
        AssertDeclarations(document.RootElement);

        const string bundled = """
            {"models":[{"slug":"gpt-6-luna","context_window":1024000,"max_context_window":1024000,"auto_compact_token_limit":900000}]}
            """;
        using var merged = JsonDocument.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gatewayJson));
        AssertDeclarations(merged.RootElement);
        Assert.All(providerModels, model =>
        {
            Assert.Same(model, _catalog.FindById(model.Id));
            Assert.Equal(model.ContextWindowTokens, _catalog.FindById(model.Id)!.ContextWindowTokens);
        });
        Assert.Equal(32_000, small.ContextWindowTokens);
        Assert.Equal(1_024_000, large.ContextWindowTokens);
        Assert.Equal(512_000, secondary.ContextWindowTokens);
        Assert.Equal(1_024_000, native.ContextWindowTokens);
        Assert.Equal(512_000, gemini.ContextWindowTokens);

        void AssertDeclarations(JsonElement root)
        {
            var rows = root.GetProperty("models").EnumerateArray().ToArray();
            Assert.Equal(actualBySlug.Count, rows.Length);
            Assert.All(rows, row =>
            {
                var actual = actualBySlug[row.GetProperty("slug").GetString()!];
                var expected = enabled ? Math.Min(actual, selected) : actual;
                Assert.Equal(expected, row.GetProperty("context_window").GetInt32());
                Assert.Equal(expected, row.GetProperty("max_context_window").GetInt32());
                Assert.Equal(expected * 9 / 10, row.GetProperty("auto_compact_token_limit").GetInt32());
                Assert.Equal(95, row.GetProperty("effective_context_window_percent").GetInt32());
            });
        }
    }

    private async Task SaveOrderedModelsAsync(
        string providerId,
        string providerName,
        IReadOnlyList<string> slugs,
        int exposedSortOrder)
    {
        var repository = _app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        await repository.UpsertProviderAsync(new StoredProvider(
            providerId,
            providerName,
            "https://example.test/v1",
            new WindowsDpapiSecretProtector().Protect("fixture-key"),
            true,
            0));
        for (var index = 0; index < slugs.Count; index++)
        {
            var slug = slugs[index];
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                $"{providerId}-model-{index}",
                providerId,
                slug,
                slug,
                GatewayConfigurationJson.SerializeCapabilities(
                    CapabilityProfile.FromSupported(Capability.TextGeneration)),
                true,
                index));
            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                $"{providerId}-exposed-{index}",
                slug,
                slug,
                ExposedModelKind.Direct.ToString(),
                $"{providerId}-model-{index}",
                null,
                true,
                exposedSortOrder + index));
        }
    }

    private void SetCatalog()
    {
        var providers = new[]
        {
            new Provider("enabled", "Enabled Provider", "http://127.0.0.1:1/v1"),
            new Provider("disabled", "Disabled Provider", "http://127.0.0.1:1/v1", isEnabled: false),
            new Provider("implicit", "Implicit Provider", "http://127.0.0.1:1/v1"),
            new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth)
        };
        var providerModels = new[]
        {
            new ProviderModel("enabled-model", "enabled", "upstream-model",
                CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
                {
                    [Capability.TextGeneration] = CapabilityState.Supported,
                    [Capability.ToolCalling] = CapabilityState.Supported,
                    [Capability.Vision] = CapabilityState.Supported,
                    [Capability.Audio] = CapabilityState.Supported,
                    [Capability.Reasoning] = CapabilityState.Supported
                }),
                displayName: "Friendly name",
                reasoningEfforts: new[] { ReasoningEffort.None, ReasoningEffort.Minimal, ReasoningEffort.High, ReasoningEffort.Low },
                defaultReasoningEffort: ReasoningEffort.Low,
                contextWindowTokens: 128_000),
            new ProviderModel("disabled-provider-model", "disabled", "hidden-model"),
            new ProviderModel("disabled-model", "enabled", "disabled-model", isEnabled: false),
            new ProviderModel("no-text-model", "enabled", "no-text-model",
                CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
                {
                    [Capability.TextGeneration] = CapabilityState.Unsupported
                })),
            new ProviderModel("implicit-model", "implicit", "implicit-upstream",
                displayName: "Implicit Display"),
            new ProviderModel("oauth-model", "oauth", "gpt-6-luna",
                CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
                {
                    [Capability.TextGeneration] = CapabilityState.Supported,
                    [Capability.ToolCalling] = CapabilityState.Supported,
                    [Capability.Reasoning] = CapabilityState.Supported
                }), displayName: "gpt-6-luna"),
            new ProviderModel("oauth-6.2-model", "oauth", "gpt-6.2-sol",
                CapabilityProfile.FromSupported(Capability.TextGeneration), displayName: "gpt-6.2-sol")
        };
        var exposed = new[]
        {
            ExposedModel.Direct("Friendly/Public ID", "Friendly name", new DirectModelMapping("enabled-model", upstreamModelId: "upstream-model")),
            ExposedModel.Direct("disabled-mapping", "Disabled mapping", new DirectModelMapping("enabled-model", isEnabled: false)),
            ExposedModel.Direct("disabled-provider-model", "Disabled provider", new DirectModelMapping("disabled-provider-model")),
            ExposedModel.Direct("disabled-model", "Disabled model", new DirectModelMapping("disabled-model")),
            ExposedModel.Direct("no-text-model", "Not text", new DirectModelMapping("no-text-model")),
            ExposedModel.Race("auto-race", "Race", new RaceModelConfig(new RaceModelMember("enabled-model")))
        };
        _catalog.ReplaceAll(providers, providerModels, exposed);
    }

    private static HttpRequestMessage CreateAuthorizedGet(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-catalog-test");
        return request;
    }

    private async Task<HttpResponseMessage> SendCodexCatalogRequestAsync()
    {
        using var request = CreateAuthorizedGet("/v1/models/codex");
        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return response;
    }
}
