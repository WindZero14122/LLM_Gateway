using System.Net;
using System.Net.Http.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexOAuthClientTests
{
    [Fact]
    public void Authorization_uri_contains_pkce_and_state_without_secrets_in_path()
    {
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client-id", scope: "openid");
        var client = new CodexOAuthClient(new HttpClient(), options);
        var uri = client.BuildAuthorizationUri("state-value", "challenge-value", new Uri("http://127.0.0.1:1234/oauth/callback/"));

        Assert.Contains("code_challenge=challenge-value", uri.Query);
        Assert.Contains("state=state-value", uri.Query);
        Assert.Contains("code_challenge_method=S256", uri.Query);
        Assert.DoesNotContain("client-secret", uri.Query);
    }

    [Fact]
    public async Task Exchange_and_refresh_parse_tokens_without_exposing_error_body()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { access_token = "access", refresh_token = "refresh", expires_in = 3600, token_type = "Bearer" })
        });
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client-id");
        var client = new CodexOAuthClient(new HttpClient(handler), options);

        var exchanged = await client.ExchangeCodeAsync("code", "verifier", new Uri("http://127.0.0.1/callback"));
        var refreshed = await client.RefreshAsync("refresh");

        Assert.Equal("access", exchanged.AccessToken);
        Assert.Equal("refresh", exchanged.RefreshToken);
        Assert.Equal("access", refreshed.AccessToken);
        Assert.DoesNotContain("access", refreshed.ToString());
    }

    [Fact]
    public async Task Non_success_token_response_maps_error_code_and_does_not_leak_body()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { error = "invalid_grant", refresh_token = "do-not-leak" })
        });
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client-id");
        var client = new CodexOAuthClient(new HttpClient(handler), options);

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => client.RefreshAsync("refresh"));

        Assert.Equal("invalid_grant", exception.Code);
        Assert.DoesNotContain("do-not-leak", exception.Message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
