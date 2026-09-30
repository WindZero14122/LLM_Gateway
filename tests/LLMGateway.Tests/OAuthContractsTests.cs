using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class OAuthContractsTests
{
    [Fact]
    public void Legacy_provider_constructor_defaults_to_api_key_kind()
    {
        var provider = new Provider("provider", "Provider", "https://example.test");

        Assert.Equal(ProviderKind.OpenAiCompatibleApiKey, provider.Kind);
    }

    [Fact]
    public void Provider_can_explicitly_select_codex_kind_without_changing_endpoint_invariant()
    {
        var provider = new Provider(
            "codex",
            "Codex",
            "https://chatgpt.com",
            ProviderKind.CodexOAuth);

        Assert.Equal(ProviderKind.CodexOAuth, provider.Kind);
        Assert.Equal("https://chatgpt.com/", provider.BaseUrl);
    }

    [Fact]
    public void SenseNova_Responses_provider_defaults_to_the_responses_protocol()
    {
        var provider = new Provider(
            "sensenova-responses",
            "商汤日日新 Responses",
            "https://token.sensenova.cn/v1",
            ProviderKind.SenseNovaResponsesApiKey);

        Assert.Equal(ProviderKind.SenseNovaResponsesApiKey, provider.Kind);
        Assert.Equal(UpstreamProtocol.Responses, provider.Protocol);
    }

    [Fact]
    public void Existing_SenseNova_provider_kinds_keep_chat_completions_default()
    {
        var current = new Provider("current", "SenseNova", "https://example.test/v1", ProviderKind.SenseNovaApiKey);
        var legacy = new Provider("legacy", "SenseNova Legacy", "https://example.test/v1", ProviderKind.SenseNovaLegacyApiKey);

        Assert.Equal(UpstreamProtocol.ChatCompletions, current.Protocol);
        Assert.Equal(UpstreamProtocol.ChatCompletions, legacy.Protocol);
    }

    [Fact]
    public void Codex_provider_can_leave_api_key_endpoint_empty()
    {
        var provider = new Provider("codex", "Codex", string.Empty, ProviderKind.CodexOAuth);

        Assert.Equal(string.Empty, provider.BaseUrl);
        var exception = Assert.Throws<InvalidOperationException>(() => provider.EndpointUri);
        Assert.Contains("OAuth-backed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sensitive_authorization_values_are_not_exposed_by_to_string()
    {
        var apiKey = new ProviderAuthorization.ApiKey("api-secret");
        var oauth = new ProviderAuthorization.OAuth(
            "account",
            "access-secret",
            DateTimeOffset.UtcNow.AddHours(1));
        var tokenSet = new OAuthTokenSet(
            "access-secret",
            "refresh-secret",
            "id-secret",
            "Bearer",
            DateTimeOffset.UtcNow.AddHours(1),
            null);

        Assert.DoesNotContain("api-secret", apiKey.ToString());
        Assert.DoesNotContain("access-secret", oauth.ToString());
        Assert.DoesNotContain("refresh-secret", tokenSet.ToString());
    }

    [Fact]
    public void OAuth_authorization_copies_metadata_instead_of_retaining_mutable_dictionary()
    {
        var metadata = new Dictionary<string, string> { ["project"] = "one" };
        var authorization = new ProviderAuthorization.OAuth(
            "account",
            "secret",
            DateTimeOffset.UtcNow.AddHours(1),
            metadata);

        metadata["project"] = "two";

        Assert.Equal("one", authorization.Metadata["project"]);
    }
}
