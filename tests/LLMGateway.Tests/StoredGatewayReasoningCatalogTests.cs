using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class StoredGatewayReasoningCatalogTests
{
    [Fact]
    public void Direct_model_resolves_configured_reasoning_tiers_in_order()
    {
        var snapshot = Snapshot(
            [Model("m1", efforts: [ReasoningEffort.High, ReasoningEffort.Low])],
            [Direct("public", "m1")]);

        Assert.Equal(new[] { ReasoningEffort.High, ReasoningEffort.Low }, Build(snapshot)[0].ReasoningEfforts);
    }

    [Fact]
    public void Unsupported_reasoning_is_returned_as_empty()
    {
        var snapshot = Snapshot(
            [Model("m1", CapabilityState.Unsupported)],
            [Direct("public", "m1")]);

        Assert.Empty(Build(snapshot)[0].ReasoningEfforts);
    }

    [Fact]
    public void Disabled_or_dangling_direct_chain_and_exposed_rows_are_excluded()
    {
        var providers = new[]
        {
            Provider("provider"),
            Provider("off-provider", enabled: false)
        };
        var models = new[]
        {
            Model("enabled", providerId: "provider"),
            Model("disabled-model", enabled: false),
            Model("off-chain", providerId: "off-provider")
        };
        var exposed = new[]
        {
            Direct("valid", "enabled"),
            Direct("disabled-provider-model", "disabled-model"),
            Direct("disabled-provider", "off-chain"),
            Direct("dangling", "missing"),
            new StoredExposedModel("off", "off-exposed", "Off", "Direct", "enabled", null, false, 4)
        };

        var result = Build(Snapshot(models, exposed, providers));
        Assert.Contains(result, static item => item.PublicModelId == "valid");
        Assert.Contains(result, static item => item.PublicModelId == "provider/enabled");
        Assert.DoesNotContain(result, static item => item.PublicModelId is "disabled-provider-model" or "disabled-provider" or "dangling" or "off-exposed");
    }

    [Fact]
    public void Race_uses_ordered_intersection_of_enabled_members()
    {
        var models = new[]
        {
            Model("first", efforts: [ReasoningEffort.High, ReasoningEffort.Low, ReasoningEffort.Max]),
            Model("second", efforts: [ReasoningEffort.Low, ReasoningEffort.High]),
            Model("third", efforts: [ReasoningEffort.High, ReasoningEffort.Low])
        };
        var pool = Pool("pool",
            PoolMember("first", 0), PoolMember("second", 1), PoolMember("third", 2));

        var result = Build(Snapshot(models, [Race("race", poolId: "pool")], pools: [pool]));

        Assert.Equal(new[] { ReasoningEffort.High, ReasoningEffort.Low }, result[0].ReasoningEfforts);
    }

    [Fact]
    public void Race_includes_enabled_fallback_members_and_skips_disabled_or_dangling_members()
    {
        var models = new[]
        {
            Model("competition", efforts: [ReasoningEffort.High, ReasoningEffort.Low]),
            Model("fallback", efforts: [ReasoningEffort.Low, ReasoningEffort.High]),
            Model("disabled", enabled: false),
            Model("pool-disabled", efforts: [ReasoningEffort.Max])
        };
        var pool = Pool("pool",
            PoolMember("competition", 0),
            PoolMember("fallback", 1, stage: RaceMemberStage.Fallback),
            PoolMember("disabled", 2),
            PoolMember("missing", 3),
            PoolMember("pool-disabled", 4, enabled: false));

        var result = Build(Snapshot(models, [Race("race", poolId: "pool")], pools: [pool]));

        Assert.Equal(new[] { ReasoningEffort.High, ReasoningEffort.Low }, result[0].ReasoningEfforts);
    }

    [Fact]
    public void Race_with_no_usable_members_is_excluded_but_empty_intersection_is_retained()
    {
        var models = new[]
        {
            Model("high", efforts: [ReasoningEffort.High]),
            Model("low", efforts: [ReasoningEffort.Low])
        };
        var pools = new[]
        {
            Pool("empty", PoolMember("missing", 0)),
            Pool("disjoint", PoolMember("high", 0), PoolMember("low", 1))
        };
        var exposed = new[] { Race("no-members", poolId: "empty"), Race("no-tiers", poolId: "disjoint") };

        var result = Build(Snapshot(models, exposed, pools: pools));

        Assert.DoesNotContain(result, static item => item.PublicModelId == "no-members");
        Assert.Empty(result.Single(static item => item.PublicModelId == "no-tiers").ReasoningEfforts);
    }

    [Fact]
    public void Race_config_json_is_used_without_a_pool_reference()
    {
        var config = new RaceModelConfig(new RaceModelMember("m1"), new RaceModelMember("m2"));
        var exposed = new StoredExposedModel("race", "race-public", "Race", "Race", null,
            GatewayConfigurationJson.SerializeRace(config), true, 0);
        var snapshot = Snapshot([
            Model("m1", efforts: [ReasoningEffort.Max, ReasoningEffort.Low]),
            Model("m2", efforts: [ReasoningEffort.Low, ReasoningEffort.Max])
        ], [exposed]);

        Assert.Equal(new[] { ReasoningEffort.Max, ReasoningEffort.Low }, Build(snapshot)[0].ReasoningEfforts);
    }

    [Fact]
    public void Duplicate_public_ids_are_deduplicated_case_insensitively()
    {
        var snapshot = Snapshot(
            [Model("m1", efforts: [ReasoningEffort.High]), Model("m2", efforts: [ReasoningEffort.Low])],
            [Direct("Public", "m1"), Direct("public", "m2")]);

        var result = Build(snapshot);

        Assert.Equal(new[] { ReasoningEffort.High }, result.Single(static item => item.PublicModelId == "Public").ReasoningEfforts);
        Assert.DoesNotContain(result, static item => item.PublicModelId == "public");
    }

    [Fact]
    public void Invalid_model_or_exposed_json_does_not_fail_the_catalog()
    {
        var malformedModel = Model("bad", capabilitiesJson: "{");
        var validModel = Model("good", efforts: [ReasoningEffort.Low]);
        var malformedRace = new StoredExposedModel("bad-race", "bad-race", "Bad", "Race", null, "{", true, 0);
        var snapshot = Snapshot([malformedModel, validModel],
            [Direct("bad-direct", "bad"), malformedRace, Direct("valid", "good")]);

        Assert.Equal(new[] { "valid", "provider/good" }, Build(snapshot).Select(static item => item.PublicModelId));
    }

    [Fact]
    public void Enabled_provider_models_are_included_with_the_gateway_implicit_id()
    {
        var providers = new[] { Provider("provider", name: "Provider Name") };
        var models = new[] { Model("model", efforts: [ReasoningEffort.Low], displayName: "Model Name") };
        var snapshot = Snapshot(models, [], providers);

        var result = Build(snapshot);

        Assert.Single(result);
        Assert.Equal("Provider Name/Model Name", result[0].PublicModelId);
        Assert.Equal(new[] { ReasoningEffort.Low }, result[0].ReasoningEfforts);
    }

    [Fact]
    public void Codex_oauth_models_use_all_reasoning_efforts_for_integrations()
    {
        var provider = Provider("oauth");
        var snapshot = new StoredGatewaySnapshot(
            [provider with { Kind = ProviderKind.CodexOAuth }],
            [Model("model", efforts: [ReasoningEffort.High], providerId: provider.Id)],
            [],
            [],
            []);

        var result = Build(snapshot);

        Assert.Equal(
            new[] { ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.XHigh, ReasoningEffort.Max },
            Assert.Single(result).ReasoningEfforts);
    }

    private static IReadOnlyList<LLMGateway.Core.Integrations.DshReasoningEffortModel> Build(StoredGatewaySnapshot snapshot)
        => StoredGatewayReasoningCatalog.Build(snapshot);

    private static StoredGatewaySnapshot Snapshot(
        IReadOnlyList<StoredProviderModel> models,
        IReadOnlyList<StoredExposedModel> exposed,
        IReadOnlyList<StoredProvider>? providers = null,
        IReadOnlyList<StoredRacePool>? pools = null)
        => new(providers ?? [Provider("provider")], models, exposed, [], pools ?? []);

    private static StoredProvider Provider(string id, bool enabled = true, string? name = null)
        => new(id, name ?? id, "https://example.test", string.Empty, enabled, 0);

    private static StoredProviderModel Model(
        string id,
        CapabilityState reasoning = CapabilityState.Supported,
        IReadOnlyList<ReasoningEffort>? efforts = null,
        string providerId = "provider",
        bool enabled = true,
        string? capabilitiesJson = null,
        string? displayName = null)
        => new(id, providerId, id, displayName ?? id,
            capabilitiesJson ?? GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = reasoning })),
            enabled, 0, ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(efforts));

    private static StoredExposedModel Direct(string id, string modelId)
        => new(id, id, id, "Direct", modelId, null, true, 0);

    private static StoredExposedModel Race(string id, string? poolId = null)
        => new(id, id, id, "Race", null, null, true, 0, poolId);

    private static StoredRacePool Pool(string id, params StoredRacePoolMember[] members)
        => new(id, id, false, members);

    private static StoredRacePoolMember PoolMember(
        string modelId,
        int priority,
        bool enabled = true,
        RaceMemberStage stage = RaceMemberStage.Competition)
        => new($"{modelId}-member", "pool", modelId, priority, enabled, stage);
}
