using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ProviderModelClipboardIdTests
{
    [Fact]
    public void Copy_previews_a_disabled_model_even_with_unconfigured_providers()
    {
        var model = new StoredProviderModel("local", "basalt", "local-7b", "Local 7B", "{}", false, 0);
        var snapshot = new StoredGatewaySnapshot(
            [
                new("system-one", "System One", "", "", true, 0, Protocol: UpstreamProtocol.SystemOne),
                new("basalt", "Basalt", "", "", false, 1, Kind: ProviderKind.Basalt),
            ],
            [model], [], [], []);

        Assert.Equal("Basalt/Local 7B", ProviderModelClipboardId.Resolve(snapshot, model));
    }

    [Fact]
    public void Copy_preserves_catalog_collision_order_and_reserves_enabled_explicit_ids()
    {
        var target = new StoredProviderModel("model-b", "provider-b", "upstream-b", "Same", "{}", true, 0);
        var earlier = new StoredProviderModel("model-a", "provider-a", "upstream-a", "same", "{}", true, 1);
        var snapshot = new StoredGatewaySnapshot(
            [
                new("provider-b", "Provider", "https://b.example", "", true, 0),
                new("provider-a", "Provider", "https://a.example", "", true, 1),
            ],
            [target, earlier],
            [
                new("pinned", "Provider/Same [provider-b/model-b]", "Pinned", "Direct", "model-a", null, true, 0),
                new("disabled", "Provider/Same [provider-b/model-b-2]", "Disabled", "Direct", "model-a", null, false, 1),
            ],
            [], []);
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            snapshot.Providers.Select(provider => new Provider(provider.Id, provider.Name, provider.BaseUrl)),
            snapshot.ProviderModels.Select(model =>
                new ProviderModel(model.Id, model.ProviderId, model.UpstreamModelId, displayName: model.DisplayName)),
            snapshot.ExposedModels.Select(model => ExposedModel.Direct(
                model.PublicModelId, model.DisplayName, new DirectModelMapping(model.DirectProviderModelId!), model.Enabled)));

        var id = ProviderModelClipboardId.Resolve(snapshot, target);

        Assert.Equal("Provider/Same [provider-b/model-b-2]", id);
        Assert.Equal(target.Id, catalog.FindEnabledByPublicModelId(id!)!.DirectMapping!.ProviderModelId);
    }

    [Fact]
    public void Earlier_draft_previews_normal_catalog_order_without_affecting_the_live_model()
    {
        var draft = new StoredProviderModel("draft", "a-draft", "draft", "Shared", "{}", true, 0);
        var live = new StoredProviderModel("live", "b-live", "live", "Shared", "{}", true, 1);
        var snapshot = new StoredGatewaySnapshot(
            [
                new("a-draft", "Provider", "", "", true, 0, Protocol: UpstreamProtocol.SystemOne),
                new("b-live", "Provider", "", "", true, 1, Kind: ProviderKind.CodexOAuth)
            ],
            [draft, live], [], [], []);

        Assert.Equal("Provider/Shared", ProviderModelClipboardId.Resolve(snapshot, live));
        Assert.Equal("Provider/Shared", ProviderModelClipboardId.Resolve(snapshot, draft));
    }

    [Fact]
    public void Copy_does_not_invent_an_id_for_a_missing_provider()
    {
        var model = new StoredProviderModel("local", "missing", "local-7b", "Local 7B", "{}", true, 0);

        Assert.Null(ProviderModelClipboardId.Resolve(new([], [model], [], [], []), model));
    }

    [Fact]
    public void Copy_ignores_stale_direct_and_race_mappings_but_reserves_a_valid_race()
    {
        var model = new StoredProviderModel("model", "provider", "upstream", "Name", "{}", true, 0);
        var snapshot = new StoredGatewaySnapshot(
            [new("provider", "Provider", "https://provider.example", "", true, 0)],
            [model],
            [
                new("stale-direct", "Provider/Name", "Stale", "Direct", "missing", null, true, 0),
                new("stale-race", "Provider/Name", "Stale", "Race", null, null, true, 1, "missing-pool"),
                new("valid-race", "Provider/Name [provider/model]", "Race", "Race", null, null, true, 2, "pool"),
            ],
            [], [new("pool", "Pool", false, [new("member", "pool", "model", 1, true)])]);

        Assert.Equal("Provider/Name", ProviderModelClipboardId.Resolve(snapshot, model));
        var validRace = snapshot.ExposedModels[2] with { PublicModelId = "Provider/Name" };
        Assert.Equal("Provider/Name [provider/model]", ProviderModelClipboardId.Resolve(
            snapshot with { ExposedModels = [validRace] }, model));
    }
}
