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

    [Fact]
    public void Codex_ascii_alias_and_legacy_unicode_id_resolve_to_the_same_explicit_model()
    {
        const string publicId = "商汤日日新/DeepSeek-V4-Flash";
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[] { new Provider("sensenova", "商汤日日新", "https://provider.example/v1") },
            new[] { new ProviderModel("deepseek", "sensenova", "deepseek-v4-flash", displayName: "DeepSeek-V4-Flash") },
            new[] { ExposedModel.Direct(publicId, "DeepSeek-V4-Flash", new DirectModelMapping("deepseek")) });

        var alias = CodexModelIdAlias.ToSlug(publicId);

        Assert.NotEqual(publicId, alias);
        Assert.All(alias, static character => Assert.InRange(character, (char)0x21, (char)0x7e));
        Assert.DoesNotContain(';', alias);
        Assert.DoesNotContain('=', alias);
        Assert.True(CodexModelIdAlias.TryDecode(alias, out var decoded));
        Assert.Equal(publicId, decoded);
        Assert.Equal("deepseek", catalog.FindEnabledByPublicModelId(alias)!.DirectMapping!.ProviderModelId);
        Assert.Equal("deepseek", catalog.FindEnabledByPublicModelId(publicId)!.DirectMapping!.ProviderModelId);
    }

    [Fact]
    public void Codex_ascii_alias_resolves_for_implicit_unicode_ids_and_long_ids()
    {
        var longProviderName = "超长" + "供应商".PadLeft(260, '名');
        const string modelName = "DeepSeek-V4-Flash";
        var provider = new Provider("provider", longProviderName, "https://provider.example/v1");
        var model = new ProviderModel("model", provider.Id, "deepseek-v4-flash", displayName: modelName);
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll([provider], [model], Array.Empty<ExposedModel>());

        var publicId = $"{longProviderName}/{modelName}";
        var alias = CodexModelIdAlias.ToSlug(publicId);

        Assert.True(alias.Length <= 256);
        Assert.False(CodexModelIdAlias.TryDecode(alias, out _));
        Assert.Equal("model", catalog.FindEnabledByPublicModelId(alias)!.DirectMapping!.ProviderModelId);
        Assert.Equal("model", catalog.FindEnabledByPublicModelId(publicId)!.DirectMapping!.ProviderModelId);
    }
}
