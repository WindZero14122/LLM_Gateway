using LLMGateway.Core;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class ProviderUpstreamRequestFactoryTests
{
    [Theory]
    [InlineData(ProviderKind.OpenCodeZenApiKey)]
    [InlineData(ProviderKind.OpenCodeGoApiKey)]
    public void OpenCodeHeaders_MapClientSessionMetadataAndUseProductUserAgent(ProviderKind kind)
    {
        var provider = new Provider("provider", "OpenCode", "https://example.test/v1", kind);
        var context = new DefaultHttpContext();
        context.Request.Headers["x-session-affinity"] = "session-123";
        context.Request.Headers["x-opencode-project"] = "project-456";
        context.Request.Headers["x-opencode-client"] = "cli";

        var headers = ProviderUpstreamRequestFactory.OpenCodeHeaders(
            provider, context.Request.Headers, "request-789", "{}")!;

        Assert.Equal("session-123", headers["x-opencode-session"]);
        Assert.Equal("project-456", headers["x-opencode-project"]);
        Assert.Equal("cli", headers["x-opencode-client"]);
        Assert.Equal("request-789", headers["x-opencode-request"]);
        Assert.StartsWith("LLMGateway/", headers["User-Agent"]);
    }

    [Fact]
    public void OpenCodeHeaders_ReadSessionIdFromRequestMetadataWhenNoHeaderIsPresent()
    {
        var provider = new Provider("provider", "OpenCode", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);

        var headers = ProviderUpstreamRequestFactory.OpenCodeHeaders(
            provider, incomingHeaders: null, requestId: "request-1", rawJson: """{"metadata":{"session_id":"session-from-body"}}""")!;

        Assert.Equal("session-from-body", headers["x-opencode-session"]);
    }

    [Fact]
    public void OpenCodeHeaders_DoNotInventUnstableSessionWhenNoSessionContextExists()
    {
        var provider = new Provider("provider", "OpenCode", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);

        var headers = ProviderUpstreamRequestFactory.OpenCodeHeaders(provider, null, "request-1", "{}")!;

        Assert.False(headers.ContainsKey("x-opencode-session"));
    }

    [Fact]
    public void OpenCodeHeaders_AreNotAddedForUnrelatedProviders()
    {
        var provider = new Provider("provider", "Other", "https://example.test/v1");

        Assert.Null(ProviderUpstreamRequestFactory.OpenCodeHeaders(provider, null, "request-1", "{}"));
    }

    [Theory]
    [InlineData("https://api.sensenova.cn/v1/llm", ProviderKind.SenseNovaLegacyApiKey, "https://api.sensenova.cn/v1/llm/chat-completions")]
    [InlineData("https://example.test/v1", ProviderKind.OpenCodeZenApiKey, "https://example.test/v1/chat/completions")]
    public void ChatCompletionsEndpoint_UsesProviderSpecificRoute(string baseUrl, ProviderKind kind, string expected)
    {
        var provider = new Provider("provider", "provider", baseUrl, kind);

        Assert.Equal(expected, ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider).ToString());
    }

    [Theory]
    [InlineData("https://token.sensenova.cn/v1", "https://token.sensenova.cn/v1/responses")]
    [InlineData("https://token.sensenova.cn/v1/", "https://token.sensenova.cn/v1/responses")]
    [InlineData("https://token.sensenova.cn/v1/responses", "https://token.sensenova.cn/v1/responses")]
    public void ResponsesEndpoint_AppendsOrPreservesResponsesPath(string baseUrl, string expected)
    {
        var provider = new Provider("provider", "SenseNova", baseUrl, ProviderKind.SenseNovaResponsesApiKey);

        Assert.Equal(expected, ProviderUpstreamRequestFactory.ResponsesEndpoint(provider).ToString());
    }
}
