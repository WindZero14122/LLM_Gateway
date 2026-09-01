using LLMGateway.Core;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class GatewayCatalogTests
{
    [Fact]
    public void Implicit_model_ids_remain_unique_and_resolve_to_the_same_model()
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[]
            {
                new Provider("provider-a", "Same Provider", "https://a.example"),
                new Provider("provider-b", "Same Provider", "https://b.example")
            },
            new[]
            {
                new ProviderModel("model-a", "provider-a", "upstream-a", displayName: "Same Model"),
                new ProviderModel("model-b", "provider-b", "upstream-b", displayName: "Same Model")
            },
            Array.Empty<ExposedModel>());

        var models = catalog.GetEnabledModels().ToArray();

        Assert.Equal(2, models.Length);
        Assert.Equal("Same Provider/Same Model", models[0].PublicModelId);
        Assert.Equal("Same Provider/Same Model [provider-b/model-b]", models[1].PublicModelId);
        Assert.NotEqual(models[0].PublicModelId, models[1].PublicModelId);

        foreach (var model in models)
        {
            var resolved = catalog.FindEnabledByPublicModelId(model.PublicModelId);

            Assert.NotNull(resolved);
            Assert.Equal(model.DirectMapping!.ProviderModelId, resolved.DirectMapping!.ProviderModelId);
        }
    }

    [Fact]
    public void Explicit_enabled_id_is_reserved_before_implicit_id_generation()
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[] { new Provider("provider-a", "Same Provider", "https://a.example") },
            new[] { new ProviderModel("model-a", "provider-a", "upstream-a", displayName: "Same Model") },
            new[]
            {
                ExposedModel.Direct(
                    "Same Provider/Same Model",
                    "Pinned",
                    new DirectModelMapping("model-a"))
            });

        var models = catalog.GetEnabledModels().ToArray();

        Assert.Equal(2, models.Length);
        Assert.Equal("Same Provider/Same Model", models[0].PublicModelId);
        Assert.Equal("Same Provider/Same Model [provider-a/model-a]", models[1].PublicModelId);
        Assert.Equal("model-a", catalog.FindEnabledByPublicModelId(models[1].PublicModelId)!.DirectMapping!.ProviderModelId);
    }
}
