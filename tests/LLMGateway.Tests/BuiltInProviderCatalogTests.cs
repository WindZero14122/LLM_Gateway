using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class BuiltInProviderCatalogTests
{
    [Fact]
    public void Antigravity_acp_is_a_visible_unpersisted_provider_entry()
    {
        var providers = BuiltInProviderCatalog.CreatePlaceholders(40, "dpapi:v1:placeholder");

        var acp = Assert.Single(providers, provider =>
            string.Equals(provider.Id, BuiltInProviderCatalog.AntigravityAcpProviderId, StringComparison.Ordinal));
        Assert.Equal("Antigravity ACP", acp.Name);
        Assert.Equal(ProviderKind.AcpAgent, acp.Kind);
        Assert.True(acp.Enabled);
        Assert.Equal(string.Empty, acp.BaseUrl);
        Assert.Equal(string.Empty, acp.ProtectedApiKey);
    }

    [Fact]
    public void Custom_acp_provider_does_not_hide_builtin_antigravity_acp()
    {
        var customAcp = new StoredProvider(
            "provider-acp-custom",
            "Custom ACP",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.AcpAgent);

        var providers = BuiltInProviderCatalog.CreateMissingPlaceholders(
            [customAcp],
            40,
            "dpapi:v1:placeholder");

        Assert.Single(providers, provider =>
            string.Equals(provider.Id, BuiltInProviderCatalog.AntigravityAcpProviderId, StringComparison.Ordinal));
    }

    [Fact]
    public void Saved_builtin_antigravity_acp_does_not_duplicate_placeholder()
    {
        var savedBuiltin = new StoredProvider(
            BuiltInProviderCatalog.AntigravityAcpProviderId,
            "Antigravity ACP",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.AcpAgent);

        var providers = BuiltInProviderCatalog.CreateMissingPlaceholders(
            [savedBuiltin],
            40,
            "dpapi:v1:placeholder");

        Assert.DoesNotContain(providers, provider =>
            string.Equals(provider.Id, BuiltInProviderCatalog.AntigravityAcpProviderId, StringComparison.Ordinal));
    }

    [Fact]
    public void Builtin_antigravity_acp_can_be_configured_directly_by_saved_id()
    {
        var savedBuiltinId = BuiltInProviderCatalog.AntigravityAcpProviderId;

        var visible = BuiltInProviderCatalog.CreateMissingPlaceholders(
            [],
            0,
            "dpapi:v1:placeholder");
        var acp = Assert.Single(visible, provider => provider.Id == savedBuiltinId);
        Assert.Equal(ProviderKind.AcpAgent, acp.Kind);
    }
}
