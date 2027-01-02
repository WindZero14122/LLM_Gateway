using LLMGateway.Core;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class GatewayCatalogTests
{
    [Fact]
    public void Derived_implicit_catalog_is_cached_and_invalidated_after_mutation()
    {
        var catalog = new GatewayCatalog();
        var provider = new Provider("provider-cache", "Cache Provider", "https://provider.example");
        catalog.ReplaceAll([provider],
            [new ProviderModel("model-cache-a", provider.Id, "upstream-a", displayName: "A")],
            Array.Empty<ExposedModel>());

        var first = catalog.GetEnabledModels();
        Assert.Same(first, catalog.GetEnabledModels());

        catalog.UpsertProviderModel(new ProviderModel("model-cache-b", provider.Id, "upstream-b", displayName: "B"));
        var afterModelUpdate = catalog.GetEnabledModels();
        Assert.NotSame(first, afterModelUpdate);
        Assert.Equal(2, afterModelUpdate.Count());

        catalog.UpsertProvider(new Provider(provider.Id, "Renamed Provider", provider.BaseUrl));
        var afterProviderUpdate = catalog.GetEnabledModels();
        Assert.NotSame(afterModelUpdate, afterProviderUpdate);
        Assert.Contains(afterProviderUpdate, model => model.PublicModelId == "Renamed Provider/A");
    }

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

        var relay = new Provider(CustomModelProtocolPolicy.RoutePrefix + "model-b", "Same Provider", "https://relay.example");
        catalog.UpsertProvider(relay);
        catalog.UpsertProviderModel(new ProviderModel("model-b", relay.Id, "upstream-b", displayName: "Same Model")
        {
            CatalogOwnerId = "provider-b"
        });
        Assert.Equal(models.Select(model => model.PublicModelId), catalog.GetEnabledModels().Select(model => model.PublicModelId));
        Assert.Equal("model-a", catalog.FindEnabledByPublicModelId(models[0].PublicModelId)!.DirectMapping!.ProviderModelId);
        Assert.Equal("model-b", catalog.FindEnabledByPublicModelId(models[1].PublicModelId)!.DirectMapping!.ProviderModelId);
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
    public void Overlapping_legacy_and_public_ids_resolve_to_the_earliest_implicit_candidate()
    {
        var catalog = CreateLegacyAndPublicIdConflictCatalog(legacyProviderId: "provider-a", publicProviderId: "provider-b");

        var resolved = catalog.FindEnabledByPublicModelId("Public Provider/Visible Model");

        Assert.NotNull(resolved);
        var providerModel = catalog.FindById(resolved.DirectMapping!.ProviderModelId)!;
        Assert.Equal("provider-a", providerModel.ProviderId);
        Assert.Equal("Public Provider/Visible Model", resolved.DirectMapping.ResolveModelId(providerModel));
    }

    [Fact]
    public void Overlapping_public_and_legacy_ids_follow_reverse_candidate_order()
    {
        var catalog = CreateLegacyAndPublicIdConflictCatalog(legacyProviderId: "provider-b", publicProviderId: "provider-a");

        var resolved = catalog.FindEnabledByPublicModelId("Public Provider/Visible Model");

        Assert.NotNull(resolved);
        var providerModel = catalog.FindById(resolved.DirectMapping!.ProviderModelId)!;
        Assert.Equal("provider-a", providerModel.ProviderId);
        Assert.Equal("upstream-public", resolved.DirectMapping.ResolveModelId(providerModel));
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
    public void Implicit_model_uses_display_name_verbatim_and_resolves_legacy_formatted_alias()
    {
        const string upstreamModelId = "deepseek-flash-v3:UpstreamCase";
        const string rawDisplayName = "deepseek-flash";
        const string rawAlias = "legacy/ProviderModel-Alias";
        const string legacyFormattedPublicId = "\u4f9b\u5e94\u5546/DeepSeek-Flash";
        var provider = new Provider("provider", "\u4f9b\u5e94\u5546", "https://provider.example/v1");
        var providerModel = new ProviderModel(
            "provider-model", provider.Id, upstreamModelId, displayName: rawDisplayName, publicModelId: rawAlias);
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll([provider], [providerModel], Array.Empty<ExposedModel>());

        var exposed = Assert.Single(catalog.GetEnabledModels());

        Assert.Equal("\u4f9b\u5e94\u5546/deepseek-flash", exposed.PublicModelId);
        Assert.Equal(rawDisplayName, exposed.DisplayName);
        Assert.Equal(rawDisplayName, providerModel.DisplayName);
        Assert.Equal(upstreamModelId, providerModel.ModelId);
        Assert.Equal(rawAlias, providerModel.PublicModelId);

        var router = new FixedModelRouter(catalog);
        var currentRoute = DirectRouteResolver.ResolveViaRouter(catalog, router, exposed.PublicModelId);
        Assert.True(currentRoute.IsResolved);
        Assert.Equal(upstreamModelId, currentRoute.UpstreamModelId);

        var legacyEncodedAlias = CodexModelIdAlias.ToSlug(legacyFormattedPublicId);
        Assert.True(CodexModelIdAlias.TryDecode(legacyEncodedAlias, out var decodedLegacyId));
        Assert.Equal(legacyFormattedPublicId, decodedLegacyId);
        var legacyRoute = DirectRouteResolver.ResolveViaRouter(catalog, router, legacyEncodedAlias);
        Assert.True(legacyRoute.IsResolved);
        Assert.Equal(upstreamModelId, legacyRoute.UpstreamModelId);
        Assert.Equal(providerModel.Id, catalog.FindEnabledByPublicModelId(rawAlias)!.DirectMapping!.ProviderModelId);
    }

    [Fact]
    public void Implicit_model_lookup_keeps_legacy_formatted_hashed_codex_alias()
    {
        var providerName = "\u4f9b\u5e94\u5546" + new string('\u540d', 260);
        const string rawDisplayName = "deepseek-flash";
        var provider = new Provider("provider", providerName, "https://provider.example/v1");
        var providerModel = new ProviderModel("provider-model", provider.Id, "raw-upstream-id", displayName: rawDisplayName);
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll([provider], [providerModel], Array.Empty<ExposedModel>());

        var exposed = Assert.Single(catalog.GetEnabledModels());
        var legacyFormattedPublicId = $"{providerName}/DeepSeek-Flash";
        var legacyFormattedAlias = CodexModelIdAlias.ToSlug(legacyFormattedPublicId);
        var currentAlias = CodexModelIdAlias.ToSlug(exposed.PublicModelId);

        Assert.StartsWith("llmgw_codex_sha256_", legacyFormattedAlias, StringComparison.Ordinal);
        Assert.StartsWith("llmgw_codex_sha256_", currentAlias, StringComparison.Ordinal);
        Assert.NotEqual(legacyFormattedAlias, currentAlias);
        Assert.Equal("provider-model", catalog.FindEnabledByPublicModelId(legacyFormattedAlias)!.DirectMapping!.ProviderModelId);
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

    [Fact]
    public void Codex_alias_from_a_renamed_provider_still_resolves_the_implicit_model()
    {
        // Mirrors the live failure: the Antigravity OAuth provider was renamed
        // from "Antigravity OAuth" to "Gemini OAuth", so the ID pinned in Codex
        // still decodes to the old provider name.
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[] { new Provider("provider-builtin-antigravity-oauth", "Gemini OAuth", "https://provider.example", ProviderKind.AntigravityOAuth) },
            new[] { new ProviderModel("gemini-flash-high", "provider-builtin-antigravity-oauth", "gemini-3.8-flash", displayName: "Gemini 3.8 Flash (High)") },
            Array.Empty<ExposedModel>());

        var staleAlias = CodexModelIdAlias.ToSlug("Antigravity OAuth/Gemini 3.8 Flash (High)");
        var currentAlias = CodexModelIdAlias.ToSlug("Gemini OAuth/Gemini 3.8 Flash (High)");

        Assert.True(CodexModelIdAlias.TryDecode(staleAlias, out var decoded));
        Assert.Equal("Antigravity OAuth/Gemini 3.8 Flash (High)", decoded);
        Assert.Equal("gemini-flash-high", catalog.FindEnabledByPublicModelId(staleAlias)!.DirectMapping!.ProviderModelId);
        Assert.Equal("gemini-flash-high", catalog.FindEnabledByPublicModelId(currentAlias)!.DirectMapping!.ProviderModelId);
        // Only the alias form is tolerant; the raw stale display ID is not a public model.
        Assert.Null(catalog.FindEnabledByPublicModelId("Antigravity OAuth/Gemini 3.8 Flash (High)"));
    }

    [Fact]
    public void Codex_alias_fails_closed_when_the_model_name_also_changed()
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[] { new Provider("provider-builtin-antigravity-oauth", "Gemini OAuth", "https://provider.example", ProviderKind.AntigravityOAuth) },
            new[] { new ProviderModel("gemini-flash-high", "provider-builtin-antigravity-oauth", "gemini-3.8-flash", displayName: "Gemini 3.8 Flash (High)") },
            Array.Empty<ExposedModel>());

        var staleAlias = CodexModelIdAlias.ToSlug("Antigravity OAuth/Gemini 3.8 Flash");

        Assert.Null(catalog.FindEnabledByPublicModelId(staleAlias));
    }

    [Fact]
    public void Codex_alias_with_identity_suffix_resolves_after_a_provider_rename()
    {
        // Both providers render the same display name, so the second implicit ID
        // carries a stable " [providerId/providerModelId]" suffix that survives a rename.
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

        var currentId = "Same Provider/Same Model [provider-b/model-b]";
        var staleAliasWithIdentity = CodexModelIdAlias.ToSlug("Different Provider/Same Model [provider-b/model-b]");

        Assert.Equal("model-b", catalog.FindEnabledByPublicModelId(staleAliasWithIdentity)!.DirectMapping!.ProviderModelId);
        Assert.Equal("model-b", catalog.FindEnabledByPublicModelId(CodexModelIdAlias.ToSlug(currentId))!.DirectMapping!.ProviderModelId);
    }

    [Fact]
    public void Codex_alias_fails_closed_when_the_model_segment_is_ambiguous()
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[]
            {
                new Provider("provider-a", "Alpha", "https://a.example"),
                new Provider("provider-b", "Beta", "https://b.example")
            },
            new[]
            {
                new ProviderModel("model-a", "provider-a", "upstream-a", displayName: "Shared"),
                new ProviderModel("model-b", "provider-b", "upstream-b", displayName: "Shared")
            },
            Array.Empty<ExposedModel>());

        var staleAlias = CodexModelIdAlias.ToSlug("Gamma/Shared");

        Assert.Null(catalog.FindEnabledByPublicModelId(staleAlias));
    }

    [Fact]
    public void Stable_slug_resolves_exposed_model_regardless_of_display_name()
    {
        var catalog = new GatewayCatalog();
        var exposedDirect = ExposedModel.Direct(
            "Antigravity OAuth/Gemini 3.8 Flash (High)",
            "Gemini Flash",
            new DirectModelMapping("model-gemini"),
            isEnabled: true,
            stableId: "exposed-gemini-stable-id");

        catalog.ReplaceAll(
            new[] { new Provider("provider-antigravity", "Antigravity OAuth", "https://provider.example", ProviderKind.AntigravityOAuth) },
            new[] { new ProviderModel("model-gemini", "provider-antigravity", "gemini-3.8-flash") },
            new[] { exposedDirect });

        var stableSlug = CodexModelIdAlias.ToStableSlug("exposed-gemini-stable-id");
        var resolved = catalog.FindEnabledByPublicModelId(stableSlug);

        Assert.NotNull(resolved);
        Assert.Equal("exposed-gemini-stable-id", resolved.StableId);
        Assert.Equal("Antigravity OAuth/Gemini 3.8 Flash (High)", resolved.PublicModelId);
        Assert.Equal("model-gemini", resolved.DirectMapping!.ProviderModelId);
    }

    [Fact]
    public void Stable_slug_resolves_implicit_provider_model_by_model_id()
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[] { new Provider("provider-builtin-antigravity-oauth", "Gemini OAuth", "https://provider.example", ProviderKind.AntigravityOAuth) },
            new[] { new ProviderModel("gemini-flash-high", "provider-builtin-antigravity-oauth", "gemini-3.8-flash", displayName: "Gemini 3.8 Flash (High)") },
            Array.Empty<ExposedModel>());

        var stableSlug = CodexModelIdAlias.ToStableSlug("gemini-flash-high");
        var resolved = catalog.FindEnabledByPublicModelId(stableSlug);

        Assert.NotNull(resolved);
        Assert.Equal("gemini-flash-high", resolved.DirectMapping!.ProviderModelId);
    }

    private static GatewayCatalog CreateLegacyAndPublicIdConflictCatalog(string legacyProviderId, string publicProviderId)
    {
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll(
            new[]
            {
                new Provider(
                    "provider-a",
                    legacyProviderId == "provider-a" ? "Legacy Provider" : "Public Provider",
                    "https://provider-a.example"),
                new Provider(
                    "provider-b",
                    legacyProviderId == "provider-b" ? "Legacy Provider" : "Public Provider",
                    "https://provider-b.example")
            },
            new[]
            {
                new ProviderModel(
                    "legacy-model",
                    legacyProviderId,
                    "Public Provider/Visible Model",
                    displayName: "Legacy Model"),
                new ProviderModel(
                    "public-model",
                    publicProviderId,
                    "upstream-public",
                    displayName: "Visible Model")
            },
            Array.Empty<ExposedModel>());
        return catalog;
    }
}
