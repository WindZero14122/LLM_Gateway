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
            ["UserInfoEndpoint"] = "https://auth.example/userinfo",
            ["DeviceAuthorizationEndpoint"] = "https://auth.example/device"
        });

        Assert.True(CodexOAuthConfiguration.TryCreate(view, out var options));
        Assert.Equal("client", options!.ClientId);
        Assert.Equal(new Uri("https://auth.example/device"), options.DeviceAuthorizationEndpoint);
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

    [Fact]
    public void Direct_options_factory_rejects_non_https_endpoints()
    {
        Assert.Throws<ArgumentException>(() => CodexOAuthOptions.Create(
            new Uri("http://auth.example/authorize"),
            new Uri("https://auth.example/token"),
            "client"));
    }

    [Fact]
    public void Compatibility_profile_requires_explicit_https_endpoint_and_identity()
    {
        var view = new DictionaryConfigurationView(new Dictionary<string, string?>
        {
            ["ResponsesEndpoint"] = "https://codex.example/responses",
            ["Originator"] = "llmgateway",
            ["UserAgent"] = "LLMGateway-Codex/0.1",
            ["Revision"] = "2",
            ["ProfileId"] = "codex-account-v2"
        });

        Assert.True(CodexOAuthConfiguration.TryCreateCompatibilityProfile(view, out var profile));
        Assert.Equal("codex-account-v2", profile!.ProfileId);
        Assert.Equal(2, profile.Revision);
        Assert.True(profile.Enabled);
    }

    [Fact]
    public void Empty_configuration_uses_built_in_openai_codex_defaults()
    {
        var view = new DictionaryConfigurationView(new Dictionary<string, string?>());

        Assert.True(CodexOAuthConfiguration.TryCreate(view, out var options));
        Assert.Equal(CodexOAuthDefaults.ClientId, options!.ClientId);
        Assert.Equal(CodexOAuthDefaults.AuthorizationEndpoint, options.AuthorizationEndpoint);
        Assert.Equal(CodexOAuthDefaults.TokenEndpoint, options.TokenEndpoint);
        Assert.Equal(CodexOAuthDefaults.Scope, options.Scope);

        Assert.True(CodexOAuthConfiguration.TryCreateCompatibilityProfile(view, out var profile));
        Assert.Equal(CodexOAuthDefaults.ResponsesEndpoint, profile!.ResponsesEndpoint);
        Assert.Equal(CodexOAuthDefaults.Originator, profile.Originator);
        Assert.Equal(CodexOAuthDefaults.UserAgent, profile.UserAgent);
        Assert.Equal(CodexOAuthDefaults.ClientVersion, profile.ClientVersion);
    }
}
