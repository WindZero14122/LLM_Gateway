using LLMGateway.Core;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class RaceInternalReuseTests
{
    [Fact]
    public async Task Disabled_internal_reuse_keeps_race_available_to_downstream_catalog_but_denies_internal_dispatch()
    {
        var catalog = CreateCatalog(enableInternalReuse: false);
        var race = catalog.FindEnabledByPublicModelId("pool");
        Assert.NotNull(race);
        Assert.True(race!.IsRace);
        Assert.DoesNotContain(catalog.GetInternalModels(), model => model.PublicModelId == "pool");

        var provider = new ProxyLookupServiceProvider();
        var service = new InternalModelExecutionService(catalog, provider);
        var result = await service.ExecuteAsync("{\"model\":\"pool\",\"messages\":[]}", "test-off");

        Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
        Assert.Contains("internal_reuse_disabled", result.Body, StringComparison.Ordinal);
        Assert.False(provider.ProxyRequested);
    }

    [Fact]
    public async Task Enabled_internal_race_is_dispatched_to_the_proxy()
    {
        var catalog = CreateCatalog(enableInternalReuse: true);
        Assert.Contains(catalog.GetInternalModels(), model => model.PublicModelId == "pool");
        var provider = new ProxyLookupServiceProvider();
        var service = new InternalModelExecutionService(catalog, provider);

        await Assert.ThrowsAsync<ProxyDispatchReachedException>(() =>
            service.ExecuteAsync("{\"model\":\"pool\",\"messages\":[]}", "test-on"));

        Assert.True(provider.ProxyRequested);
    }

    [Fact]
    public async Task Request_fields_cannot_spoof_internal_model_identity_or_enable_flag()
    {
        var catalog = CreateCatalog(enableInternalReuse: false);
        var provider = new ProxyLookupServiceProvider();
        var service = new InternalModelExecutionService(catalog, provider);

        var result = await service.ExecuteAsync(
            "{\"model\":\"pool\",\"internal\":true,\"headers\":{\"X-Internal-Call\":\"true\"},\"messages\":[]}",
            "test-spoof");

        Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
        Assert.False(provider.ProxyRequested);
    }

    [Fact]
    public void Mcp_vision_selection_requires_an_internal_pool_with_an_eligible_vision_member()
    {
        var catalog = CreateVisionCatalog(CapabilityState.Supported, enableInternalReuse: true);
        var race = catalog.FindEnabledByPublicModelId("vision-pool");
        Assert.NotNull(race);
        Assert.True(ImageRecognitionTools.CanUseRaceForVision(race!, catalog));

        var disabledPool = CreateVisionCatalog(CapabilityState.Supported, enableInternalReuse: false);
        var disabledRace = disabledPool.FindEnabledByPublicModelId("vision-pool");
        Assert.NotNull(disabledRace);
        Assert.False(ImageRecognitionTools.CanUseRaceForVision(disabledRace!, disabledPool));

        var unknownVision = CreateVisionCatalog(CapabilityState.Unknown, enableInternalReuse: true);
        var unknownRace = unknownVision.FindEnabledByPublicModelId("vision-pool");
        Assert.NotNull(unknownRace);
        Assert.False(ImageRecognitionTools.CanUseRaceForVision(unknownRace!, unknownVision));
    }

    [Fact]
    public void Hashed_codex_alias_resolves_internal_race_without_changing_direct_inventory()
    {
        var id = "竞争池/" + new string('模', 300);
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            [new Provider("provider", "Provider", "https://provider.example/v1")],
            [
                new ProviderModel("candidate", "provider", "upstream", new[] { Capability.Vision }),
                new ProviderModel("direct", "provider", "direct-upstream")
            ],
            [
                ExposedModel.Race(id, "Vision Pool", new RaceModelConfig(
                    [new RaceModelMember("candidate")], enableInternalReuse: true)),
                ExposedModel.Direct("direct-public", "Direct", new DirectModelMapping("direct"))
            ]);

        var alias = CodexModelIdAlias.ToSlug(id);
        Assert.False(CodexModelIdAlias.TryDecode(alias, out _));
        Assert.Equal(id, catalog.FindEnabledByPublicModelId(alias)!.PublicModelId);
        var internalModels = catalog.GetInternalModels().ToArray();
        var enabledDirectIds = catalog.GetEnabledModels()
            .Where(static model => model.IsDirect)
            .Select(static model => model.PublicModelId)
            .OrderBy(static modelId => modelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var internalDirectIds = internalModels
            .Where(static model => model.IsDirect)
            .Select(static model => model.PublicModelId)
            .OrderBy(static modelId => modelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // The inventory includes the race pool, its explicitly exposed direct
        // model, and both provider models naturally exposed by the catalog.
        Assert.Collection(internalModels, _ => { }, _ => { }, _ => { }, _ => { });
        Assert.Contains(internalModels, model => model.PublicModelId == id && model.IsRace);
        Assert.Equal(enabledDirectIds, internalDirectIds);
    }

    private static GatewayCatalog CreateCatalog(bool enableInternalReuse)
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[] { new Provider("provider", "Provider", "https://provider.example/v1") },
            new[] { new ProviderModel("candidate", "provider", "upstream", isEnabled: true) },
            new[]
            {
                ExposedModel.Race("pool", "Pool", new RaceModelConfig(
                    new[] { new RaceModelMember("candidate", stage: RaceMemberStage.Competition) },
                    enableInternalReuse: enableInternalReuse))
            });
        return catalog;
    }

    private static GatewayCatalog CreateVisionCatalog(CapabilityState vision, bool enableInternalReuse)
    {
        var catalog = new GatewayCatalog();
        var profile = new CapabilityProfile(new Dictionary<Capability, CapabilityState>
        {
            [Capability.TextGeneration] = CapabilityState.Supported,
            [Capability.Vision] = vision
        });
        catalog.ReplaceAll(
            [new Provider("provider", "Provider", "https://provider.example/v1")],
            [new ProviderModel("candidate", "provider", "upstream", profile)],
            [ExposedModel.Race("vision-pool", "Vision Pool", new RaceModelConfig(
                [new RaceModelMember("candidate")], enableInternalReuse: enableInternalReuse))]);
        return catalog;
    }

    private sealed class ProxyLookupServiceProvider : IServiceProvider
    {
        public bool ProxyRequested { get; private set; }

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(ChatCompletionProxy))
            {
                ProxyRequested = true;
                throw new ProxyDispatchReachedException();
            }

            return null;
        }
    }

    private sealed class ProxyDispatchReachedException : Exception { }
}
