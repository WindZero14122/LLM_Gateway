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
    public void GoFreeModel_UsesOpenCodeUserAgentAndStableCompatibleSession()
    {
        var provider = new Provider("go-provider", "OpenCode Go", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);
        var context = new DefaultHttpContext();
        context.Request.Headers["x-session-affinity"] = "codex-session-123";

        var first = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider, context.Request.Headers, "request-1", """{"model":"deepseek-v4-flash-free"}""")!;
        var retry = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider, context.Request.Headers, "request-2", """{"model":"deepseek-v4-flash-free"}""")!;

        Assert.Equal("opencode/1.19.5", first["User-Agent"]);
        Assert.True(OpenCodeGoFreeSessionIds.IsValid(first["x-opencode-session"]));
        Assert.Equal(first["x-opencode-session"], retry["x-opencode-session"]);
        Assert.Matches("^ses_[0-9a-f]{12}[A-Za-z0-9]{14}$", first["x-opencode-session"]);
    }

    [Fact]
    public void GoFreeModel_PreservesValidOpenCodeSessionAndClientUserAgent()
    {
        var provider = new Provider("go-provider", "OpenCode Go", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);
        var context = new DefaultHttpContext();
        var sessionId = CreateOpenCodeSessionId(descending: false);
        context.Request.Headers["x-opencode-session"] = sessionId;
        context.Request.Headers["User-Agent"] = "OpenCode/2.2.3";

        var headers = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider, context.Request.Headers, "request-1", """{"model":"big-pickle"}""")!;

        Assert.Equal(sessionId, headers["x-opencode-session"]);
        Assert.Equal("OpenCode/2.2.3", headers["User-Agent"]);
    }

    [Fact]
    public void GoFreeModel_PreservesDescendingOpenCodeSession()
    {
        var provider = new Provider("go-provider", "OpenCode Go", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);
        var sessionId = CreateOpenCodeSessionId(descending: true);
        var context = new DefaultHttpContext();
        context.Request.Headers["x-opencode-session"] = sessionId;

        var headers = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider, context.Request.Headers, "request-1", """{"model":"big-pickle"}""")!;

        Assert.Equal(sessionId, headers["x-opencode-session"]);
    }

    [Theory]
    [InlineData("opencode/1.19.5 ai-sdk/provider-utils/4.0.23", "opencode/1.19.5 ai-sdk/provider-utils/4.0.23")]
    [InlineData("OpenCode/latest/1.18.31/cli", "OpenCode/latest/1.18.31/cli")]
    [InlineData("opencode/1.16.9", "opencode/1.19.5")]
    [InlineData("opencode/latest", "opencode/1.19.5")]
    [InlineData("llm-gateway/0.67.0", "opencode/1.19.5")]
    public void GoFreeModel_AcceptsOnlyCompatibleOpenCodeUserAgents(string input, string expected)
    {
        var provider = new Provider("go-provider", "OpenCode Go", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);
        var context = new DefaultHttpContext();
        context.Request.Headers["User-Agent"] = input;
        context.Request.Headers["x-opencode-session"] = CreateOpenCodeSessionId(descending: false);

        var headers = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider, context.Request.Headers, "request-1", """{"model":"big-pickle"}""")!;

        Assert.Equal(expected, headers["User-Agent"]);
    }

    [Theory]
    [InlineData(ProviderKind.OpenCodeGoApiKey, """{"model":"minimax-m2.7"}""")]
    [InlineData(ProviderKind.OpenCodeZenApiKey, """{"model":"deepseek-v4-flash-free"}""")]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey, """{"model":"deepseek-v4-flash-free"}""")]
    public void GoFreeHeaders_DoNotAffectPaidOrOtherProviders(ProviderKind kind, string requestJson)
    {
        var provider = new Provider("provider", "Provider", "https://example.test/v1", kind);

        var headers = ProviderUpstreamRequestFactory.OpenCodeHeaders(provider, null, "request-1", requestJson);

        if (kind == ProviderKind.OpenAiCompatibleApiKey)
        {
            Assert.Null(headers);
            return;
        }
        Assert.StartsWith("LLMGateway/", headers!["User-Agent"]);
        Assert.False(headers.ContainsKey("x-opencode-session"));
    }

    [Fact]
    public void GoFreeModel_UsesRequestScopedSessionWhenNoConversationIsAvailable()
    {
        var provider = new Provider("go-provider", "OpenCode Go", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);

        var first = ProviderUpstreamRequestFactory.UpstreamHeaders(provider, null, "request-same", """{"model":"mimo-v2.6-free"}""")!;
        var retry = ProviderUpstreamRequestFactory.UpstreamHeaders(provider, null, "request-same", """{"model":"mimo-v2.6-free"}""")!;
        var next = ProviderUpstreamRequestFactory.UpstreamHeaders(provider, null, "request-next", """{"model":"mimo-v2.6-free"}""")!;

        Assert.Equal(first["x-opencode-session"], retry["x-opencode-session"]);
        Assert.NotEqual(first["x-opencode-session"], next["x-opencode-session"]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"model":12}""")]
    [InlineData("invalid json")]
    public void GoFreeModelDetection_FailsOpenForMalformedOrUnexpectedBodies(string requestJson)
    {
        var provider = new Provider("go-provider", "OpenCode Go", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);

        var headers = ProviderUpstreamRequestFactory.OpenCodeHeaders(provider, null, "request-1", requestJson)!;

        Assert.StartsWith("LLMGateway/", headers["User-Agent"]);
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

    [Theory]
    [InlineData("https://embed.example.test/v1", "https://embed.example.test/v1/embeddings")]
    [InlineData("https://embed.example.test/v1/", "https://embed.example.test/v1/embeddings")]
    [InlineData("https://embed.example.test/v1/chat/completions", "https://embed.example.test/v1/embeddings")]
    [InlineData("https://embed.example.test/v1/embeddings", "https://embed.example.test/v1/embeddings")]
    public void EmbeddingsEndpoint_AppendsOrNormalizesEmbeddingsPath(string baseUrl, string expected)
    {
        var provider = new Provider("provider", "Embedding provider", baseUrl);

        Assert.Equal(expected, ProviderUpstreamRequestFactory.EmbeddingsEndpoint(provider).ToString());
    }

    private static string CreateOpenCodeSessionId(bool descending)
    {
        const long mask = 0xFFFFFFFFFFFF;
        var encoded = ((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() << 12) + 1) & mask;
        if (descending) encoded = ~encoded & mask;
        return "ses_" + encoded.ToString("x12") + "0123456789abcd";
    }
}
