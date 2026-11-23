using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Codex;

namespace LLMGateway.Tests;

public sealed class CodexResponsesClientTests
{
    [Theory]
    [InlineData("gpt-6.1-sol")]
    [InlineData("gpt-6.2-sol")]
    [InlineData("gpt-6.2-astra")]
    public async Task Built_in_inference_sends_current_client_headers_and_exact_model_without_catalog_credentials(string modelId)
    {
        var handler = new CaptureHandler(request =>
        {
            Assert.Equal(CodexOAuthDefaults.ResponsesEndpoint, request.RequestUri);
            Assert.Equal("0.169.1", request.Headers.GetValues("Version").Single());
            Assert.Equal("codex_cli_rs/0.169.1", request.Headers.UserAgent.ToString());
            Assert.Equal("inference-only-token", request.Headers.Authorization!.Parameter);
            using var document = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal(modelId, document.RootElement.GetProperty("model").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: done\n\n") };
        });
        var client = new CodexResponsesClient(new HttpClient(handler), CodexCompatibilityProfile.Create(
            CodexOAuthDefaults.ResponsesEndpoint, CodexOAuthDefaults.Originator, CodexOAuthDefaults.UserAgent));
        await using var response = await client.SendAsync("inference-only-token", "{\"model\":\"" + modelId + "\"}", true);
        Assert.Equal(200, response.StatusCode);
    }

    [Fact]
    public async Task Unconfigured_profile_fails_closed_before_network_request()
    {
        var handler = new CaptureHandler(_ => throw new InvalidOperationException("network must not be called"));
        var client = new CodexResponsesClient(new HttpClient(handler), CodexCompatibilityProfile.Unconfigured());

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => client.SendAsync("access-secret", "{}", false));

        Assert.Equal("codex_protocol_profile_unconfigured", exception.Code);
    }

    [Fact]
    public async Task Sends_raw_json_with_codex_authorization_headers()
    {
        HttpRequestMessage? captured = null;
        string? sent = null;
        var handler = new CaptureHandler(request =>
        {
            captured = request;
            sent = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: done\n\n")
            };
        });
        var profile = CodexCompatibilityProfile.Create(new Uri("https://codex.example/responses"), "codex-client", "LLMGateway-Codex/0.1");
        var client = new CodexResponsesClient(new HttpClient(handler), profile);
        const string payload = "{\"model\":\"gpt-codex\",\"future_field\":true}";

        await using var response = await client.SendAsync(
            "access-secret",
            payload,
            true,
            chatGptAccountId: "acct-123");
        var request = Assert.IsType<HttpRequestMessage>(captured);

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(profile.ResponsesEndpoint, request.RequestUri);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("access-secret", request.Headers.Authorization.Parameter);
        Assert.Equal("codex-client", request.Headers.GetValues("originator").Single());
        Assert.Equal(CodexOAuthDefaults.ClientVersion, request.Headers.GetValues("Version").Single());
        Assert.Equal(CodexOAuthDefaults.ResponsesBeta, request.Headers.GetValues("OpenAI-Beta").Single());
        Assert.True(Guid.TryParse(request.Headers.GetValues("session_id").Single(), out _));
        Assert.Equal("acct-123", request.Headers.GetValues("ChatGPT-Account-Id").Single());
        Assert.Contains("text/event-stream", request.Headers.Accept.ToString());
        using var document = JsonDocument.Parse(sent!);
        Assert.True(document.RootElement.GetProperty("future_field").GetBoolean());
    }

    [Fact]
    public async Task Sends_explicit_session_id_when_provided()
    {
        HttpRequestMessage? captured = null;
        var handler = new CaptureHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: done\n\n")
            };
        });
        var profile = CodexCompatibilityProfile.Create(new Uri("https://codex.example/responses"), "codex-client", "LLMGateway-Codex/0.1");
        var client = new CodexResponsesClient(new HttpClient(handler), profile);
        const string explicitSessionId = "session-fixed-affinity-12345";

        await using var response = await client.SendAsync(
            "access-secret",
            "{\"model\":\"gpt-codex\"}",
            true,
            chatGptAccountId: "acct-123",
            sessionId: explicitSessionId);

        var request = Assert.IsType<HttpRequestMessage>(captured);
        Assert.Equal(explicitSessionId, request.Headers.GetValues("session_id").Single());
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }
}
