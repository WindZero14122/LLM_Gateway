using System.Net;
using System.Text.Json;
using LLMGateway.Providers.Codex;

namespace LLMGateway.Tests;

public sealed class CodexResponsesClientTests
{
    [Fact]
    public async Task Sends_raw_json_with_codex_authorization_headers()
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
        const string payload = "{\"model\":\"gpt-codex\",\"future_field\":true}";

        await using var response = await client.SendAsync("access-secret", payload, true);
        var sent = await captured!.Content!.ReadAsStringAsync();

        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal(profile.ResponsesEndpoint, captured.RequestUri);
        Assert.Equal("Bearer", captured.Headers.Authorization!.Scheme);
        Assert.Equal("access-secret", captured.Headers.Authorization.Parameter);
        Assert.Equal("codex-client", captured.Headers.GetValues("originator").Single());
        Assert.Contains("text/event-stream", captured.Headers.Accept.ToString());
        using var document = JsonDocument.Parse(sent);
        Assert.True(document.RootElement.GetProperty("future_field").GetBoolean());
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }
}
