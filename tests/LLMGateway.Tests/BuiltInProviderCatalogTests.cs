using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class BuiltInProviderCatalogTests
{
    [Theory]
    [InlineData(ProviderKind.OpenCodeZenApiKey)]
    [InlineData(ProviderKind.OpenCodeGoApiKey)]
    public void OpenCode_templates_require_one_opaque_key(ProviderKind kind)
    {
        var template = BuiltInProviderCatalog.AddTemplates.Single(row => row.Kind == kind);
        Assert.True(template.AcceptsApiKey("single-token-fixture"));
        Assert.False(template.AcceptsApiKey("two tokens"));
        Assert.False(template.AcceptsApiKey("two\nlines"));
        Assert.False(template.AcceptsApiKey(string.Empty));
    }

    [Fact]
    public void Add_templates_include_each_current_preset_once_without_changing_upstream_defaults()
    {
        var templates = BuiltInProviderCatalog.AddTemplates;
        Assert.Collection(templates,
            row => Assert.Equal(new("OpenCode Zen", ProviderKind.OpenCodeZenApiKey, "https://opencode.ai/zen/v1", UpstreamProtocol.ChatCompletions, true), row),
            row => Assert.Equal(new("OpenCode Go", ProviderKind.OpenCodeGoApiKey, OpenCodeProviderEndpoints.GoBaseUrl, UpstreamProtocol.ChatCompletions, true), row),
            row => Assert.Equal(new("商汤日日新", ProviderKind.SenseNovaResponsesApiKey, "https://token.sensenova.cn/v1", UpstreamProtocol.Responses, true), row),
            row => Assert.Equal(new("CommandCode", ProviderKind.CommandCodeApiKey, "https://api.commandcode.ai/provider/v1", UpstreamProtocol.ChatCompletions, true), row),
            row => Assert.Equal(new("OpenAI OAuth", ProviderKind.CodexOAuth, "", UpstreamProtocol.Responses, false), row),
            row => Assert.Equal(new("Google OAuth", ProviderKind.AntigravityOAuth, "", UpstreamProtocol.ChatCompletions, false), row),
            row => Assert.Equal(new("WorkBuddy", ProviderKind.WorkBuddyOAuth, "https://copilot.tencent.com", UpstreamProtocol.ChatCompletions, false), row),
            row => Assert.Equal(new("Antigravity ACP", ProviderKind.AcpAgent, "", UpstreamProtocol.ChatCompletions, false, true), row));

        var legacy = BuiltInProviderCatalog.CreatePlaceholders(0, "protected-marker");
        Assert.All(templates.Zip(legacy), pair =>
        {
            Assert.Equal(pair.Second.Kind, pair.First.Kind);
            Assert.Equal(pair.Second.BaseUrl, pair.First.BaseUrl);
            Assert.Equal(pair.Second.Protocol ?? UpstreamProtocol.ChatCompletions, pair.First.Protocol);
        });
    }

    [Fact]
    public void Api_key_templates_create_independent_normal_ids_only_with_protected_values()
    {
        Assert.All(BuiltInProviderCatalog.AddTemplates.Where(row => row.RequiresApiKey), template =>
        {
            Assert.Throws<ArgumentException>(() => template.CreateUnlinked("provider-new-a", 10));
            Assert.Throws<ArgumentException>(() => template.CreateUnlinked("provider-builtin-opencode-zen", 10, "protected-fixture"));
            var first = template.CreateUnlinked("provider-new-a", 10, "protected-fixture");
            var second = template.CreateUnlinked("provider-new-b", 11, "protected-other");
            Assert.Equal("provider-new-a", first.Id);
            Assert.Equal("provider-new-b", second.Id);
            Assert.Equal("protected-fixture", first.ProtectedApiKey);
            Assert.Equal("protected-other", second.ProtectedApiKey);
            Assert.Equal(template.Kind, first.Kind);
            Assert.Equal(template.Protocol, first.Protocol);
            Assert.Equal(template.BaseUrl, first.BaseUrl);
            Assert.Equal(template.DisplayName, first.Name);
            Assert.Equal(10, first.SortOrder);
            Assert.Null(first.PrimaryCredentialId);
            Assert.Equal(0, first.CredentialRevision);
        });
    }

    [Fact]
    public void OAuth_templates_have_no_keys_and_only_antigravity_acp_uses_the_fixed_setup_id()
    {
        var entries = BuiltInProviderCatalog.AddTemplates.Where(row => !row.RequiresApiKey).ToArray();
        Assert.Single(entries, row => row.IsAntigravityAcp);
        Assert.All(entries, template =>
        {
            var row = template.CreateUnlinked("provider-new", 10);
            Assert.Equal(template.IsAntigravityAcp ? BuiltInProviderCatalog.AntigravityAcpProviderId : "provider-new", row.Id);
            Assert.Empty(row.ProtectedApiKey);
            Assert.Null(row.PrimaryCredentialId);
            Assert.Equal(0, row.CredentialRevision);
            Assert.Throws<ArgumentException>(() => template.CreateUnlinked("provider-new", 10, "not-accepted"));
        });
    }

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
