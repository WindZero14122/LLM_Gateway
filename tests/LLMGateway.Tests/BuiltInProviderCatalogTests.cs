using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class BuiltInProviderCatalogTests
{
    [Fact]
    public void Bailian_is_a_single_ui_only_entry_even_with_generic_chat_providers()
    {
        var chat = new StoredProvider("chat", "阿里云百炼", "https://dashscope.aliyuncs.com/compatible-mode/v1",
            "protected-chat", true, 0);

        foreach (StoredProvider[] providers in new[] { Array.Empty<StoredProvider>(), new[] { chat } })
        {
            var entry = Assert.Single(BuiltInProviderCatalog.CreateMissingPlaceholders(providers, 40, "protected-marker"),
                BuiltInProviderCatalog.IsBailianEntry);
            Assert.True(BuiltInProviderCatalog.IsBuiltIn(entry));
            Assert.Equal("阿里云百炼", entry.Name);
            Assert.Empty(entry.BaseUrl);
            Assert.Empty(entry.ProtectedApiKey);
            Assert.Null(entry.Protocol);
            Assert.Empty(BuiltInProviderCatalog.GetBailianSystemOneWorkspaces(providers));
        }
    }

    [Fact]
    public void Bailian_routes_to_one_unconfigured_system_one_provider()
    {
        const string suffix = ".cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone";
        var first = new StoredProvider("old-a", "Shared name", "https://workspace-a" + suffix, "protected-a", true, 10,
            Protocol: UpstreamProtocol.SystemOne, PrimaryCredentialId: "primary-a", CredentialRevision: 7);
        var second = first with { Id = "old-b", ProtectedApiKey = "protected-b", Enabled = false, PrimaryCredentialId = "primary-b" };
        var chat = first with { Id = "chat", BaseUrl = "https://workspace-a.cn-beijing.maas.aliyuncs.com/compatible-mode/v1", Protocol = null };
        var sameUrlWrongProtocol = first with { Id = "custom", Protocol = UpstreamProtocol.ChatCompletions };
        var unrelatedSystemOne = first with { Id = "other", BaseUrl = "https://example.com/systemone" };
        var unconfigured = first with
        {
            Id = BuiltInProviderCatalog.BailianProfilePrefix + "draft",
            BaseUrl = string.Empty,
            ProtectedApiKey = "protected-marker"
        };
        StoredProvider[] saved = [first, chat, second, sameUrlWrongProtocol, unrelatedSystemOne, unconfigured];

        var entry = Assert.Single(BuiltInProviderCatalog.CreateMissingPlaceholders(saved, 40, "protected-marker"),
            BuiltInProviderCatalog.IsBailianEntry);
        var workspaces = BuiltInProviderCatalog.GetBailianSystemOneWorkspaces(saved);
        Assert.Collection(workspaces,
            provider => Assert.Same(first, provider),
            provider => Assert.Same(second, provider),
            provider => Assert.Same(unconfigured, provider));
        Assert.All(workspaces, provider => Assert.True(BuiltInProviderCatalog.IsBailianSystemOneWorkspace(provider)));
        Assert.DoesNotContain(workspaces, provider => provider.Id == entry.Id);
    }

    [Fact]
    public void Bailian_entry_stays_visible_but_never_hides_saved_system_one_providers()
    {
        const string suffix = ".cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone";
        var first = new StoredProvider(
            BuiltInProviderCatalog.BailianProfilePrefix + "one",
            "First",
            "https://first" + suffix,
            "dpapi:v1:b25l",
            true,
            0,
            Protocol: UpstreamProtocol.SystemOne);
        var second = first with { Id = "legacy-two", Name = "Second" };

        var cards = BuiltInProviderCatalog.CreateMissingPlaceholders(
            [first, second], 20, "dpapi:v1:bWFya2Vy");

        Assert.Contains(cards, BuiltInProviderCatalog.IsBailianEntry);
        Assert.DoesNotContain(cards, entry => entry.Id == first.Id || entry.Id == second.Id);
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
