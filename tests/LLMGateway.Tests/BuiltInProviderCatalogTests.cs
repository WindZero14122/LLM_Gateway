using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class BuiltInProviderCatalogTests
{
    [Fact]
    public void Bailian_is_not_a_builtin_entry_and_saved_generic_providers_remain_user_managed()
    {
        const string suffix = ".cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone";
        var saved = new StoredProvider("old-a", "Bailian workspace", "https://workspace-a" + suffix, "protected-a", true, 10,
            Protocol: UpstreamProtocol.SystemOne, PrimaryCredentialId: "primary-a", CredentialRevision: 7);
        var defaults = BuiltInProviderCatalog.CreateMissingPlaceholders([], 40, "protected-marker");
        var withSaved = BuiltInProviderCatalog.CreateMissingPlaceholders([saved], 40, "protected-marker");

        Assert.DoesNotContain(defaults, provider => provider.Name.Contains("百炼", StringComparison.Ordinal));
        Assert.DoesNotContain(withSaved, provider => provider.Name.Contains("百炼", StringComparison.Ordinal));
        Assert.False(BuiltInProviderCatalog.IsBuiltIn(saved));
        Assert.Equal("old-a", saved.Id);
        Assert.Equal("protected-a", saved.ProtectedApiKey);
        Assert.Equal(UpstreamProtocol.SystemOne, saved.Protocol);
    }

    [Fact]
    public void OAuth_builtins_use_vendor_display_names()
    {
        var providers = BuiltInProviderCatalog.CreatePlaceholders(40, "dpapi:v1:placeholder");

        Assert.Equal("OpenAI OAuth", providers.Single(provider =>
            string.Equals(provider.Id, "provider-builtin-codex-oauth", StringComparison.Ordinal)).Name);
        Assert.Equal("Google OAuth", providers.Single(provider =>
            string.Equals(provider.Id, "provider-builtin-antigravity-oauth", StringComparison.Ordinal)).Name);
    }

    [Fact]
    public void Persisted_custom_oauth_names_are_preserved_while_placeholders_use_vendor_names()
    {
        var custom = new StoredProvider(
            "provider-custom-oauth", "My OpenAI", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.CodexOAuth);
        var placeholder = BuiltInProviderCatalog.CreatePlaceholders(10, "dpapi:v1:placeholder")
            .Single(provider => provider.Id == "provider-builtin-codex-oauth");

        Assert.Equal("My OpenAI", BuiltInProviderCatalog.ResolveDisplayName(custom, isPersisted: true));
        Assert.Equal("OpenAI OAuth", BuiltInProviderCatalog.ResolveDisplayName(placeholder, isPersisted: false));
    }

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
