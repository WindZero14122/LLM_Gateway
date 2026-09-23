using System.Net;
using System.Security.Cryptography;
using System.Text;
using LLMGateway.Infrastructure.ToDo;

namespace LLMGateway.Tests;

public sealed class MicrosoftToDoOAuthClientTests
{
    private const string ClientId = "test-public-client-id";
    private static readonly Uri RedirectUri = new("http://localhost:49152/oauth/callback/");

    [Fact]
    public void AuthorizationUri_UsesCommonV2PkceAndDelegatedScopes()
    {
        var verifier = MicrosoftToDoOAuthClient.CreateCodeVerifier();
        var challenge = MicrosoftToDoOAuthClient.CreateCodeChallenge(verifier);
        var uri = MicrosoftToDoOAuthClient.BuildAuthorizationUri(ClientId, RedirectUri, "state-value", challenge);
        var query = ParseForm(uri.Query);

        Assert.Equal("https://login.microsoftonline.com/common/oauth2/v2.0/authorize", uri.GetLeftPart(UriPartial.Path));
        Assert.Equal(ClientId, query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal(RedirectUri.AbsoluteUri, query["redirect_uri"]);
        Assert.Equal("query", query["response_mode"]);
        Assert.Equal("offline_access User.Read Tasks.ReadWrite", query["scope"]);
        Assert.Equal("state-value", query["state"]);
        Assert.Equal(challenge, query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.DoesNotContain("client_secret", uri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CodeVerifier_IsRandomUrlSafeAndProducesRfc7636S256Challenge()
    {
        var first = MicrosoftToDoOAuthClient.CreateCodeVerifier();
        var second = MicrosoftToDoOAuthClient.CreateCodeVerifier();
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(first)))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        Assert.Equal(43, first.Length);
        Assert.NotEqual(first, second);
        Assert.Matches("^[A-Za-z0-9._~-]+$", first);
        Assert.Equal(expected, MicrosoftToDoOAuthClient.CreateCodeChallenge(first));
    }

    [Fact]
    public async Task AuthorizationCodeForm_UsesSameRedirectAndVerifierWithoutClientSecret()
    {
        using var form = MicrosoftToDoOAuthClient.BuildAuthorizationCodeForm(
            ClientId,
            "authorization-code-value",
            RedirectUri,
            MicrosoftToDoOAuthClient.CreateCodeVerifier());
        var body = ParseForm(await form.ReadAsStringAsync());

        Assert.Equal(ClientId, body["client_id"]);
        Assert.Equal("authorization_code", body["grant_type"]);
        Assert.Equal("authorization-code-value", body["code"]);
        Assert.Equal(RedirectUri.AbsoluteUri, body["redirect_uri"]);
        Assert.Equal("offline_access User.Read Tasks.ReadWrite", body["scope"]);
        Assert.Matches("^[A-Za-z0-9._~-]{43,128}$", body["code_verifier"]);
        Assert.DoesNotContain("client_secret", body.Keys);
    }

    [Fact]
    public async Task RefreshForm_ContainsClientIdRefreshGrantAndScopesOnly()
    {
        using var form = MicrosoftToDoOAuthClient.BuildRefreshTokenForm(ClientId, "refresh-token-value");
        var body = ParseForm(await form.ReadAsStringAsync());

        Assert.Equal(ClientId, body["client_id"]);
        Assert.Equal("refresh_token", body["grant_type"]);
        Assert.Equal("refresh-token-value", body["refresh_token"]);
        Assert.Equal("offline_access User.Read Tasks.ReadWrite", body["scope"]);
        Assert.DoesNotContain("client_secret", body.Keys);
        Assert.Equal(4, body.Count);
    }

    [Fact]
    public async Task ExchangeAuthorizationCode_PostsToCommonV2AndReturnsTokensInMemory()
    {
        Uri? observedUri = null;
        string? observedContentType = null;
        string? observedBody = null;
        var handler = new RecordingHandler(async (request, cancellationToken) =>
        {
            observedUri = request.RequestUri;
            observedContentType = request.Content!.Headers.ContentType!.MediaType;
            observedBody = await request.Content.ReadAsStringAsync(cancellationToken);
            return JsonResponse("""
                {"token_type":"Bearer","access_token":"access-value","refresh_token":"refresh-value","expires_in":3600,"scope":"User.Read Tasks.ReadWrite"}
                """);
        });
        using var client = new MicrosoftToDoOAuthClient(handler);
        var verifier = MicrosoftToDoOAuthClient.CreateCodeVerifier();

        var tokens = await client.ExchangeAuthorizationCodeAsync(
            ClientId,
            "code-value",
            verifier,
            RedirectUri);

        Assert.Equal("https://login.microsoftonline.com/common/oauth2/v2.0/token", observedUri!.AbsoluteUri);
        Assert.Equal("application/x-www-form-urlencoded", observedContentType);
        var body = ParseForm(observedBody!);
        Assert.Equal(RedirectUri.AbsoluteUri, body["redirect_uri"]);
        Assert.Equal(verifier, body["code_verifier"]);
        Assert.Equal("code-value", body["code"]);
        Assert.DoesNotContain("client_secret", body.Keys);
        Assert.Equal("access-value", tokens.AccessToken);
        Assert.Equal("refresh-value", tokens.RefreshToken);
        Assert.Equal("User.Read Tasks.ReadWrite", tokens.Scope);
        Assert.InRange(tokens.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
    }

    [Fact]
    public async Task RefreshAsync_RetainsOldRefreshTokenIfResponseDoesNotRotateIt()
    {
        string? observedBody = null;
        var handler = new RecordingHandler(async (request, cancellationToken) =>
        {
            observedBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse("""
                {"token_type":"Bearer","access_token":"new-access","expires_in":1800}
                """
            );
        });
        using var client = new MicrosoftToDoOAuthClient(handler);

        var tokens = await client.RefreshAsync(ClientId, "current-refresh");
        var body = ParseForm(observedBody!);

        Assert.Equal("refresh_token", body["grant_type"]);
        Assert.Equal("current-refresh", body["refresh_token"]);
        Assert.Equal("new-access", tokens.AccessToken);
        Assert.Equal("current-refresh", tokens.RefreshToken);
    }

    [Fact]
    public async Task AuthorizeAsync_ValidatesStateRetriesForgedCallbackAndExchangesMatchingPkceCode()
    {
        string? tokenRequestBody = null;
        var handler = new RecordingHandler(async (request, cancellationToken) =>
        {
            tokenRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse("""
                {"token_type":"Bearer","access_token":"interactive-access","refresh_token":"interactive-refresh","expires_in":600}
                """
            );
        });
        Uri? authorizationUri = null;
        Task? callbackTask = null;
        Func<Uri, CancellationToken, Task> browserLauncher = (uri, cancellationToken) =>
        {
            authorizationUri = uri;
            var query = ParseForm(uri.Query);
            var redirect = new Uri(query["redirect_uri"]);
            callbackTask = SimulateBrowserCallbackAsync(redirect, query["state"], cancellationToken);
            return Task.CompletedTask;
        };
        using var client = new MicrosoftToDoOAuthClient(handler, browserLauncher);

        var tokens = await client.AuthorizeAsync(ClientId);
        await callbackTask!;

        Assert.NotNull(authorizationUri);
        var authorizationQuery = ParseForm(authorizationUri!.Query);
        var codeBody = ParseForm(tokenRequestBody!);
        Assert.StartsWith("http://localhost:", authorizationQuery["redirect_uri"], StringComparison.Ordinal);
        Assert.Equal(authorizationQuery["redirect_uri"], codeBody["redirect_uri"]);
        Assert.Equal("real-code", codeBody["code"]);
        Assert.Equal(authorizationQuery["code_challenge"], MicrosoftToDoOAuthClient.CreateCodeChallenge(codeBody["code_verifier"]));
        Assert.Equal("interactive-access", tokens.AccessToken);
    }

    private static async Task SimulateBrowserCallbackAsync(Uri redirect, string state, CancellationToken cancellationToken)
    {
        using var callbackClient = new HttpClient();
        var forgedResponse = await callbackClient.GetAsync(
            new Uri(redirect + "?code=forged&state=wrong-state"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, forgedResponse.StatusCode);

        var acceptedResponse = await callbackClient.GetAsync(
            new Uri(redirect + "?code=real-code&state=" + Uri.EscapeDataString(state)),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, acceptedResponse.StatusCode);
        var page = await acceptedResponse.Content.ReadAsStringAsync(cancellationToken);
        Assert.Contains("Sign-in completed", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TokenResponseSize_IsBounded()
    {
        var handler = new RecordingHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[1024 * 1024 + 1])
            };
            return Task.FromResult(response);
        });
        using var client = new MicrosoftToDoOAuthClient(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.RefreshAsync(ClientId, "refresh-token"));
    }

    [Fact]
    public async Task TokenRequest_UsesConfiguredTimeout()
    {
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return JsonResponse("{}");
        });
        using var client = new MicrosoftToDoOAuthClient(handler, requestTimeout: TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RefreshAsync(ClientId, "refresh-token"));
    }

    [Fact]
    public async Task TokenHttpErrors_DoNotEchoResponseBody()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("sensitive-provider-response")
        }));
        using var client = new MicrosoftToDoOAuthClient(handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.RefreshAsync(ClientId, "refresh-token"));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.DoesNotContain("sensitive-provider-response", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://localhost:49152/oauth/callback/")]
    [InlineData("http://example.com:49152/oauth/callback/")]
    [InlineData("http://localhost:49152/wrong/")]
    public void AuthorizationUri_RejectsNonLoopbackOrUnregisteredRedirect(string redirect)
    {
        Assert.Throws<ArgumentException>(() => MicrosoftToDoOAuthClient.BuildAuthorizationUri(
            ClientId,
            new Uri(redirect),
            "state-value",
            MicrosoftToDoOAuthClient.CreateCodeChallenge(MicrosoftToDoOAuthClient.CreateCodeVerifier())));
    }

    private static Dictionary<string, string> ParseForm(string form)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in form.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = part.IndexOf('=');
            var key = Uri.UnescapeDataString(split < 0 ? part : part[..split].Replace('+', ' '));
            var value = Uri.UnescapeDataString(split < 0 ? string.Empty : part[(split + 1)..].Replace('+', ' '));
            result.Add(key, value);
        }

        return result;
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
