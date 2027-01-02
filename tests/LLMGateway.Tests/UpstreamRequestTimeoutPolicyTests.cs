using LLMGateway.Core;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class UpstreamRequestTimeoutPolicyTests
{
    [Theory]
    [InlineData(10, 300)]
    [InlineData(120, 300)]
    [InlineData(600, 600)]
    [InlineData(null, null)]
    public void Codex_inference_protects_short_test_timeouts_and_preserves_long_or_unlimited(int? configured, int? expected)
    {
        var provider = new Provider("codex", "OpenAI", string.Empty,
            ProviderKind.CodexOAuth, timeoutSeconds: configured);
        Assert.Equal(expected, UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Theory]
    [InlineData(10, 300)]
    [InlineData(120, 300)]
    [InlineData(600, 600)]
    public void Antigravity_short_configured_timeout_does_not_cut_off_inference(int configured, int expected)
    {
        var provider = new Provider("antigravity", "Antigravity", string.Empty,
            ProviderKind.AntigravityOAuth, timeoutSeconds: configured);

        Assert.Equal(expected, UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Fact]
    public void Antigravity_unlimited_timeout_remains_unlimited()
    {
        var provider = new Provider("antigravity", "Antigravity", string.Empty,
            ProviderKind.AntigravityOAuth, timeoutSeconds: null);

        Assert.Null(UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Theory]
    [InlineData(10, 300)]
    [InlineData(120, 300)]
    [InlineData(600, 600)]
    public void Command_code_short_configured_timeout_does_not_cut_off_inference(int configured, int expected)
    {
        var provider = new Provider("commandcode", "CommandCode", "https://api.commandcode.ai/provider/v1",
            timeoutSeconds: configured);

        Assert.Equal(expected, UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Fact]
    public void Command_code_unlimited_timeout_remains_unlimited()
    {
        var provider = new Provider("commandcode", "CommandCode", "https://api.commandcode.ai/provider/v1",
            timeoutSeconds: null);

        Assert.Null(UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Theory]
    [InlineData(ProviderKind.SenseNovaResponsesApiKey, "https://token.sensenova.cn/v1", 10, 300)]
    [InlineData(ProviderKind.SenseNovaResponsesApiKey, "https://token.sensenova.cn/v1", 30, 300)]
    [InlineData(ProviderKind.SenseNovaLegacyApiKey, "https://api.sensenova.cn/v1", 120, 300)]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey, "https://token.sensenova.cn/v1", 30, 300)]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey, "https://api.sensenova.cn/v1", 10, 300)]
    [InlineData(ProviderKind.SenseNovaResponsesApiKey, "https://token.sensenova.cn/v1", 600, 600)]
    public void SenseNova_short_configured_timeout_does_not_cut_off_inference(
        ProviderKind kind, string baseUrl, int configured, int expected)
    {
        var provider = new Provider("sensenova", "商汤日日新", baseUrl, kind, timeoutSeconds: configured);

        Assert.Equal(expected, UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Fact]
    public void SenseNova_unlimited_timeout_remains_unlimited()
    {
        var provider = new Provider("sensenova", "商汤日日新", "https://token.sensenova.cn/v1",
            ProviderKind.SenseNovaResponsesApiKey, timeoutSeconds: null);

        Assert.Null(UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Fact]
    public void Other_providers_keep_their_configured_timeout()
    {
        var provider = new Provider("third-party", "Third party", "https://example.test/v1",
            timeoutSeconds: 10);

        Assert.Equal(10, UpstreamRequestTimeoutPolicy.ResolveSeconds(provider));
    }

    [Theory]
    [InlineData(10, 300)]
    [InlineData(299, 300)]
    [InlineData(300, 300)]
    [InlineData(600, 600)]
    public void Compatible_provider_compaction_raises_only_short_timeouts(int configured, int expected)
    {
        var provider = new Provider("third-party", "Third party", "https://example.test/v1",
            timeoutSeconds: configured);

        Assert.Equal(expected, UpstreamRequestTimeoutPolicy.ResolveSeconds(provider, isCompactionTurn: true));
    }

    [Fact]
    public void Compaction_preserves_an_unlimited_timeout()
    {
        var provider = new Provider("third-party", "Third party", "https://example.test/v1",
            timeoutSeconds: null);

        Assert.Null(UpstreamRequestTimeoutPolicy.ResolveSeconds(provider, isCompactionTurn: true));
    }
}
