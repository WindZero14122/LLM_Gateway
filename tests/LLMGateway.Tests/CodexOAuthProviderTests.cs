using System.Net;
using System.Net.Http.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexOAuthProviderTests
{
    [Fact]
    public async Task Browser_login_round_trip_consumes_transaction_once()
    {
        var calls = 0;
        var handler = new StubHandler(request =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "access", refresh_token = "refresh", expires_in = 3600 }) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { sub = "subject", email = "user@example.test", name = "Test User" }) };
        });
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client-id", userInfoEndpoint: new Uri("https://auth.example/userinfo"));
        var provider = new CodexOAuthProvider(new CodexOAuthClient(new HttpClient(handler), options), new InMemoryOAuthLoginTransactionStore());
        var pkce = PkceChallenge.Create();
        var state = PkceChallenge.CreateState();
        var start = await provider.StartLoginAsync(new OAuthLoginOptions("tx", new Uri("http://127.0.0.1:1234/oauth/callback/"), pkce.CodeChallenge, state, pkce.CodeVerifier));

        var result = await provider.CompleteLoginAsync(new OAuthCallback(start.TransactionId, "code", state, null, null));
        var replay = await Assert.ThrowsAsync<OAuthTokenException>(() => provider.CompleteLoginAsync(new OAuthCallback(start.TransactionId, "code", state, null, null)));

        Assert.Equal("subject", result.Identity.SubjectId);
        Assert.Equal("access", result.Tokens.AccessToken);
        Assert.Equal("oauth_login_transaction_invalid", replay.Code);
        Assert.Equal(2, calls);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
