using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class CodexSubagentModelCatalogTests
{
    [Fact]
    public void Build_includes_explicit_direct_implicit_direct_and_race_models()
    {
        var snapshot = Snapshot(
            [
                Provider("p1", "Provider One"),
                Provider("p2", "Provider Two")
            ],
            [
                Model("explicit-model", "p1", "Explicit", [ReasoningEffort.High]),
                Model("direct-model", "p1", "Direct", [ReasoningEffort.Medium]),
                Model("race-a", "p1", "Race A", [ReasoningEffort.High, ReasoningEffort.Low]),
                Model("race-b", "p2", "Race B", [ReasoningEffort.Low, ReasoningEffort.High])
            ],
            [
                Direct("exposed", "explicit-model"),
                Race("race-pool", "pool")
            ],
            [Pool("pool", Member("race-a"), Member("race-b"))]);

        var candidates = CodexSubagentModelCatalog.Build(snapshot);

        Assert.Contains(candidates, item => item.Kind == CodexSubagentCandidateKind.GatewayExposed &&
            item.ExposedModelId == "exposed" && item.ProviderModelId == "explicit-model");
        Assert.Contains(candidates, item => item.Kind == CodexSubagentCandidateKind.GatewayRace &&
            item.ExposedModelId == "race-pool" && item.PublicModelId == "race-pool");
        Assert.Contains(candidates, item => item.Kind == CodexSubagentCandidateKind.GatewayDirect &&
            item.ProviderModelId == "direct-model" && item.PublicModelId == "Provider One/Direct");
        Assert.Contains(candidates, item => item.Kind == CodexSubagentCandidateKind.GatewayDirect &&
            item.ProviderModelId == "race-a" && item.PublicModelId == "Provider One/Race A");
        Assert.Contains(candidates, item => item.Kind == CodexSubagentCandidateKind.GatewayDirect &&
            item.ProviderModelId == "race-b" && item.PublicModelId == "Provider Two/Race B");

        var exposed = candidates.Single(item => item.ExposedModelId == "exposed");
        Assert.Equal("Provider One/exposed", exposed.EffectiveDisplayLabel);

        var race = candidates.Single(item => item.ExposedModelId == "race-pool");
        Assert.Equal("竞争池/race-pool", race.EffectiveDisplayLabel);

        var direct = candidates.Single(item => item.ProviderModelId == "direct-model");
        Assert.Equal("Provider One/Direct", direct.EffectiveDisplayLabel);
    }

    [Fact]
    public void Display_label_formats_as_provider_slash_model_name_without_redundancy()
    {
        var snapshot = Snapshot(
            [Provider("p1", "OpenAI 账号"), Provider("p2", "DeepSeek")],
            [
                Model("m1", "p1", "GPT-6.1-Sol", [ReasoningEffort.High]),
                Model("m2", "p2", "Flash", [ReasoningEffort.Low])
            ],
            [
                Direct("exp-1", "m1"),
                Race("race-flash", "pool")
            ],
            [Pool("pool", Member("m2"))]);

        var candidates = CodexSubagentModelCatalog.Build(snapshot);

        var directExposed = candidates.Single(item => item.ExposedModelId == "exp-1");
        Assert.Equal("OpenAI 账号/exp-1", directExposed.EffectiveDisplayLabel);

        var raceExposed = candidates.Single(item => item.ExposedModelId == "race-flash");
        Assert.Equal("竞争池/race-flash", raceExposed.EffectiveDisplayLabel);

        var directModel = candidates.Single(item => item.ProviderModelId == "m1" && item.Kind == CodexSubagentCandidateKind.GatewayDirect);
        Assert.Equal("OpenAI 账号/GPT-6.1-Sol", directModel.EffectiveDisplayLabel);
    }

    [Fact]
    public void Implicit_ids_use_the_same_collision_suffixes_and_ordering_as_gateway_catalog()
    {
        var snapshot = Snapshot(
            [Provider("p1", "Provider"), Provider("p2", "Provider")],
            [Model("m1", "p1", "Same", [ReasoningEffort.Low]), Model("m2", "p2", "Same", [ReasoningEffort.Low])],
            []);

        var implicitCandidates = CodexSubagentModelCatalog.Build(snapshot)
            .Where(static item => item.Kind == CodexSubagentCandidateKind.GatewayDirect)
            .ToArray();

        Assert.Equal([
            "Provider/Same",
            "Provider/Same [p2/m2]"
        ], implicitCandidates.Select(static item => item.PublicModelId));
    }

    [Fact]
    public void Disabled_provider_model_and_exposed_rows_are_excluded()
    {
        var snapshot = Snapshot(
            [Provider("on", "On"), Provider("off", "Off", enabled: false)],
            [
                Model("model-on", "on", "On", [ReasoningEffort.Low]),
                Model("model-off", "on", "Off", [ReasoningEffort.Low], enabled: false),
                Model("model-provider-off", "off", "Hidden", [ReasoningEffort.Low])
            ],
            [
                Direct("enabled", "model-on"),
                Direct("disabled", "model-off", enabled: false),
                Direct("provider-off", "model-provider-off")
            ]);

        var candidates = CodexSubagentModelCatalog.Build(snapshot);

        Assert.Contains(candidates, item => item.ExposedModelId == "enabled");
        Assert.Contains(candidates, item => item.PublicModelId == "On/On");
        Assert.DoesNotContain(candidates, item => item.ExposedModelId is "disabled" or "provider-off");
        Assert.DoesNotContain(candidates, item => item.ProviderModelId is "model-off" or "model-provider-off");
    }

    [Fact]
    public void Provider_model_id_remains_stable_when_display_names_change()
    {
        var first = CodexSubagentModelCatalog.Build(Snapshot(
            [Provider("p1", "Before")], [Model("m1", "p1", "Old", [ReasoningEffort.Low])], []))
            .Single(static item => item.Kind == CodexSubagentCandidateKind.GatewayDirect);
        var second = CodexSubagentModelCatalog.Build(Snapshot(
            [Provider("p1", "After")], [Model("m1", "p1", "New", [ReasoningEffort.Low])], []))
            .Single(static item => item.Kind == CodexSubagentCandidateKind.GatewayDirect);

        Assert.Equal("m1", first.ProviderModelId);
        Assert.Equal(first.ProviderModelId, second.ProviderModelId);
        Assert.NotEqual(first.PublicModelId, second.PublicModelId);
    }

    [Fact]
    public void Codex_oauth_direct_model_uses_native_upstream_catalog_slug()
    {
        var provider = new StoredProvider(
            "oauth", "OpenAI 账号", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.CodexOAuth);
        var model = new StoredProviderModel(
            "provider-model-luna", provider.Id, "gpt-6-luna", "GPT-6 Luna",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            true, 0,
            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(
                [ReasoningEffort.Low, ReasoningEffort.High, ReasoningEffort.Max]));

        var candidate = CodexSubagentModelCatalog.Build(Snapshot([provider], [model], []))
            .Single(static item => item.Kind == CodexSubagentCandidateKind.GatewayDirect);

        Assert.Equal("OpenAI 账号/GPT-6 Luna", candidate.PublicModelId);
        Assert.Equal("gpt-6-luna", candidate.CatalogSlug);
        Assert.Equal("provider-model-luna", candidate.ProviderModelId);
    }

    [Fact]
    public void Codex_oauth_exposed_direct_model_keeps_stable_catalog_slug()
    {
        var provider = new StoredProvider(
            "oauth", "OpenAI 账号", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.CodexOAuth);
        var model = new StoredProviderModel(
            "provider-model-luna", provider.Id, "gpt-6-luna", "GPT-6 Luna",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            true, 0,
            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(
                [ReasoningEffort.Low, ReasoningEffort.High, ReasoningEffort.Max]));
        var exposed = new StoredExposedModel(
            "oauth-exposed", "OpenAI 账号/GPT-6 Luna", "GPT-6 Luna", "Direct",
            model.Id, null, true, 0);

        var candidate = CodexSubagentModelCatalog.Build(Snapshot([provider], [model], [exposed]))
            .Single(static item => item.ExposedModelId == "oauth-exposed");

        Assert.Equal(CodexModelIdAlias.ToStableSlug("oauth-exposed"), candidate.CatalogSlug);
        Assert.Equal("provider-model-luna", candidate.ProviderModelId);

        var nativeExposed = new StoredExposedModel(
            "oauth-native", "gpt-6-luna", "GPT-6 Luna", "Direct",
            model.Id, null, true, 0);
        var nativeCandidates = CodexSubagentModelCatalog.Build(Snapshot(
            [provider], [model], [nativeExposed])).ToArray();

        Assert.Equal(CodexModelIdAlias.ToStableSlug("oauth-native"),
            nativeCandidates.Single(static item => item.ExposedModelId == "oauth-native").CatalogSlug);
        Assert.Equal(CodexModelIdAlias.ToStableSlug("oauth-native"),
            nativeCandidates.Single(static item =>
                item.Kind == CodexSubagentCandidateKind.GatewayDirect &&
                item.ProviderModelId == "provider-model-luna").CatalogSlug);
    }

    [Fact]
    public void Duplicate_codex_oauth_native_slug_only_belongs_to_first_catalog_route()
    {
        var firstProvider = new StoredProvider(
            "oauth-one", "OpenAI-One", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.CodexOAuth);
        var secondProvider = new StoredProvider(
            "oauth-two", "OpenAI-Two", string.Empty, string.Empty, true, 1,
            Kind: ProviderKind.CodexOAuth);
        var firstModel = new StoredProviderModel(
            "oauth-model-one", firstProvider.Id, "gpt-6-luna", "Luna",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            true, 0,
            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts([ReasoningEffort.High]));
        var secondModel = new StoredProviderModel(
            "oauth-model-two", secondProvider.Id, "gpt-6-luna", "Luna",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            true, 0,
            ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts([ReasoningEffort.High]));

        var candidates = CodexSubagentModelCatalog.Build(Snapshot(
            [firstProvider, secondProvider], [firstModel, secondModel], []))
            .Where(static item => item.Kind == CodexSubagentCandidateKind.GatewayDirect)
            .ToArray();

        Assert.Equal("gpt-6-luna", candidates.Single(item => item.ProviderModelId == firstModel.Id).CatalogSlug);
        Assert.Equal("OpenAI-Two/Luna", candidates.Single(item => item.ProviderModelId == secondModel.Id).CatalogSlug);
    }

    [Fact]
    public void Codex_oauth_models_use_all_reasoning_efforts_for_subagent_picker()
    {
        var provider = new StoredProvider(
            "oauth", "OpenAI OAuth", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.CodexOAuth);
        var model = Model("oauth-model", provider.Id, "GPT-6 Luna", [ReasoningEffort.High]);

        var candidate = Assert.Single(CodexSubagentModelCatalog.Build(
            Snapshot([provider], [model], [])));

        Assert.Equal(
            new[] { ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.XHigh, ReasoningEffort.Max },
            candidate.ReasoningEfforts);
    }

    private static StoredGatewaySnapshot Snapshot(
        IReadOnlyList<StoredProvider> providers,
        IReadOnlyList<StoredProviderModel> models,
        IReadOnlyList<StoredExposedModel> exposed,
        IReadOnlyList<StoredRacePool>? pools = null)
        => new(providers, models, exposed, [], pools ?? []);

    private static StoredProvider Provider(string id, string name, bool enabled = true)
        => new(id, name, "https://example.test", "", enabled, 0);

    private static StoredProviderModel Model(
        string id,
        string providerId,
        string displayName,
        IReadOnlyList<ReasoningEffort> efforts,
        bool enabled = true)
        => new(id, providerId, id, displayName,
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState> { [Capability.Reasoning] = CapabilityState.Supported })),
            enabled, 0, ReasoningEffortsJson: GatewayConfigurationJson.SerializeReasoningEfforts(efforts));

    private static StoredExposedModel Direct(string id, string modelId, bool enabled = true)
        => new(id, id, id, "Direct", modelId, null, enabled, 0);

    private static StoredExposedModel Race(string id, string poolId, bool enabled = true)
        => new(id, id, id, "Race", null, null, enabled, 0, poolId);

    private static StoredRacePool Pool(string id, params StoredRacePoolMember[] members)
        => new(id, id, false, members);

    private static StoredRacePoolMember Member(string modelId)
        => new(modelId + "-member", "pool", modelId, 0, true);
}
