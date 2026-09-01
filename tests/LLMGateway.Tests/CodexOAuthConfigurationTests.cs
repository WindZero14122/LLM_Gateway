using LLMGateway.Providers.Codex;

namespace LLMGateway.Tests;

public sealed class CodexOAuthConfigurationTests
{
    [Fact]
    public void Valid_explicit_configuration_is_accepted()
    {
        var view = new DictionaryConfigurationView(new Dictionary<string, string?>
        {
            ["AuthorizationEndpoint"] = "https://auth.example/authorize",
            ["TokenEndpoint"] = "https://auth.example/token",
            ["ClientId"] = "client",
            ["UserInfoEndpoint"] = "https://auth.example/userinfo"
        });

        Assert.True(CodexOAuthConfiguration.TryCreate(view, out var options));
        Assert.Equal("client", options!.ClientId);
    }

    [Fact]
    public void Missing_or_non_http_configuration_is_rejected()
    {
        var view = new DictionaryConfigurationView(new Dictionary<string, string?>
        {
            ["AuthorizationEndpoint"] = "http://auth.example/authorize",
            ["TokenEndpoint"] = "https://auth.example/token",
            ["ClientId"] = "client"
        });

        Assert.False(CodexOAuthConfiguration.TryCreate(view, out _));
    }
}

