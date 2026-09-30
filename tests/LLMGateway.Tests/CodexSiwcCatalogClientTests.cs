using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Providers.Codex;

namespace LLMGateway.Tests;

public sealed class CodexSiwcCatalogClientTests
{
    private static readonly Uri RedirectUri = new("http://127.0.0.1:1455/auth/callback");
    private const string IssuedClientId = "oaiapp_issued-client";
    private const string Nonce = "expected-nonce";
    private const string Verifier = "pkce-verifier";

    [Fact]
    public void Authorization_uri_uses_dynamic_registration_then_issued_id_without_initial_hint_on_reauth()
    {
        var first = CodexSiwcCatalogClient.BuildAuthorizationUri(
            "urn:uuid:host-1", RedirectUri, "state-1", Nonce, "challenge-1");
        var firstQuery = ParseQuery(first.Query);

        Assert.Equal("https://auth.openai.com/api/accounts/authorize", first.GetLeftPart(UriPartial.Path));
        Assert.Equal("dynamic_agent_client", firstQuery["client_id"]);
        Assert.Equal("LLM Gateway", firstQuery["agent_name_hint"]);
        Assert.Equal("urn:uuid:host-1", firstQuery["ext_agent_host_id"]);
        Assert.Equal("code", firstQuery["response_type"]);
        Assert.Equal(RedirectUri.AbsoluteUri, firstQuery["redirect_uri"]);
        Assert.Equal(CodexSiwcCatalogClient.RequestedScope, firstQuery["scope"]);
        Assert.Equal("state-1", firstQuery["state"]);
        Assert.Equal(Nonce, firstQuery["nonce"]);
        Assert.Equal("challenge-1", firstQuery["code_challenge"]);
        Assert.Equal("S256", firstQuery["code_challenge_method"]);
        Assert.Equal(CodexSiwcCatalogClient.Resource, firstQuery["resource"]);

        var returning = CodexSiwcCatalogClient.BuildAuthorizationUri(
            "urn:uuid:host-1", RedirectUri, "state-2", "nonce-2", "challenge-2", IssuedClientId);
        var returningQuery = ParseQuery(returning.Query);
        Assert.Equal(IssuedClientId, returningQuery["client_id"]);
        Assert.False(returningQuery.ContainsKey("agent_name_hint"));
        Assert.Equal(RedirectUri.AbsoluteUri, returningQuery["redirect_uri"]);
    }

    [Fact]
    public async Task Code_exchange_posts_exact_form_requires_direct_scope_and_validates_signed_identity()
    {
        using var signingKey = RSA.Create(2048);
        var idToken = CreateIdToken(signingKey, IssuedClientId, Nonce, ["secondary-client"], IssuedClientId);
        HttpRequestMessage? tokenRequest = null;
        string? tokenFormBody = null;
        var handler = new FakeHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                tokenRequest = request;
                tokenFormBody = await request.Content!.ReadAsStringAsync();
                return JsonResponse(new
                {
                    access_token = "access-secret",
                    refresh_token = "refresh-secret",
                    id_token = idToken,
                    token_type = "Bearer",
                    expires_in = 3600,
                    scope = CodexSiwcCatalogClient.RequestedScope
                });
            }
            Assert.Equal("https://auth.example.test/.well-known/jwks.json", request.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(CreateJwks(signingKey), Encoding.UTF8, "application/json")
            };
        });
        var client = new CodexSiwcCatalogClient(
            new HttpClient(handler), new Uri("https://auth.example.test/.well-known/jwks.json"));

        var result = await client.ExchangeCodeAsync("authorization-code", IssuedClientId, Verifier, RedirectUri, Nonce);

        Assert.NotNull(tokenRequest);
        Assert.Equal(HttpMethod.Post, tokenRequest!.Method);
        Assert.Equal(CodexSiwcCatalogClient.TokenEndpoint, tokenRequest.RequestUri!.ToString());
        Assert.Equal("application/x-www-form-urlencoded", tokenRequest.Content!.Headers.ContentType!.MediaType);
        var form = ParseForm(tokenFormBody!);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal(IssuedClientId, form["client_id"]);
        Assert.Equal("authorization-code", form["code"]);
        Assert.Equal(Verifier, form["code_verifier"]);
        Assert.Equal(RedirectUri.AbsoluteUri, form["redirect_uri"]);
        Assert.Equal(CodexSiwcCatalogClient.Resource, form["resource"]);
        Assert.Equal(6, form.Count);
        Assert.Equal("subject-123", result.Identity.Subject);
        Assert.Equal("person@example.test", result.Identity.Email);
        Assert.Equal("Gateway User", result.Identity.Name);
        Assert.Equal("access-secret", result.Tokens.AccessToken);
        Assert.Equal("refresh-secret", result.Tokens.RefreshToken);
        Assert.Equal(CodexSiwcCatalogClient.RequestedScope, result.Tokens.Scope);
        Assert.DoesNotContain("access-secret", result.ToString());
        Assert.DoesNotContain("refresh-secret", result.ToString());
        Assert.DoesNotContain("access-secret", result.Tokens.ToString());
    }

    [Fact]
    public async Task Code_exchange_rejects_token_response_without_direct_scope_before_jwks_fetch()
    {
        var jwksRequested = false;
        var handler = new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(new
                {
                    access_token = "access-secret",
                    refresh_token = "refresh-secret",
                    id_token = "unused",
                    token_type = "Bearer",
                    expires_in = 3600,
                    scope = "openid profile email"
                }));
            }
            jwksRequested = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var client = new CodexSiwcCatalogClient(new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<CodexSiwcException>(() =>
            client.ExchangeCodeAsync("code", IssuedClientId, Verifier, RedirectUri, Nonce));

        Assert.Equal("siwc_direct_scope_missing", exception.Code);
        Assert.False(jwksRequested);
        Assert.DoesNotContain("access-secret", exception.ToString());
    }

    [Theory]
    [InlineData("nonce")]
    [InlineData("audience")]
    [InlineData("multi_audience_missing_azp")]
    [InlineData("multi_audience_wrong_azp")]
    [InlineData("wrong_azp")]
    [InlineData("signature")]
    public async Task Code_exchange_rejects_id_token_with_wrong_nonce_audience_or_signature(string invalidation)
    {
        using var signingKey = RSA.Create(2048);
        using var wrongSigningKey = RSA.Create(2048);
        var idToken = CreateIdToken(
            invalidation == "signature" ? wrongSigningKey : signingKey,
            invalidation == "audience" ? "another-client" : IssuedClientId,
            invalidation == "nonce" ? "another-nonce" : Nonce,
            invalidation.StartsWith("multi_audience_", StringComparison.Ordinal) ? ["second-client"] : null,
            invalidation is "multi_audience_wrong_azp" or "wrong_azp" ? "another-client" : null);
        var handler = new FakeHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal)
                ? JsonResponse(new
                {
                    access_token = "access-secret",
                    refresh_token = "refresh-secret",
                    id_token = idToken,
                    token_type = "Bearer",
                    expires_in = 3600,
                    scope = CodexSiwcCatalogClient.RequestedScope
                })
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(CreateJwks(signingKey), Encoding.UTF8, "application/json")
                }));
        var client = new CodexSiwcCatalogClient(
            new HttpClient(handler), new Uri("https://auth.example.test/jwks"));

        var exception = await Assert.ThrowsAsync<CodexSiwcException>(() =>
            client.ExchangeCodeAsync("code", IssuedClientId, Verifier, RedirectUri, Nonce));

        Assert.Equal("siwc_id_token_invalid", exception.Code);
        Assert.DoesNotContain("access-secret", exception.ToString());
    }

    [Fact]
    public async Task Refresh_posts_without_scope_and_returns_rotated_tokens()
    {
        HttpRequestMessage? captured = null;
        string? formBody = null;
        var handler = new FakeHandler(async request =>
        {
            captured = request;
            formBody = await request.Content!.ReadAsStringAsync();
            return JsonResponse(new
            {
                access_token = "rotated-access-secret",
                refresh_token = "rotated-refresh-secret",
                token_type = "Bearer",
                expires_in = 1800
            });
        });
        var client = new CodexSiwcCatalogClient(new HttpClient(handler));

        var tokens = await client.RefreshAsync(IssuedClientId, "old-refresh-secret");

        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Post, captured!.Method);
        Assert.Equal(CodexSiwcCatalogClient.TokenEndpoint, captured.RequestUri!.ToString());
        var form = ParseForm(formBody!);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal(IssuedClientId, form["client_id"]);
        Assert.Equal("old-refresh-secret", form["refresh_token"]);
        Assert.Equal(CodexSiwcCatalogClient.Resource, form["resource"]);
        Assert.False(form.ContainsKey("scope"));
        Assert.Equal("rotated-access-secret", tokens.AccessToken);
        Assert.Equal("rotated-refresh-secret", tokens.RefreshToken);
        Assert.Null(tokens.IdToken);
        Assert.DoesNotContain("rotated-access-secret", tokens.ToString());
        Assert.DoesNotContain("rotated-refresh-secret", tokens.ToString());
    }

    [Fact]
    public async Task Model_catalog_uses_bearer_filters_non_list_entries_and_preserves_order()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHandler(request =>
        {
            captured = request;
            return Task.FromResult(JsonResponse(new
            {
                models = new object[]
                {
                    new { slug = "gpt-6.1-sol", display_name = "GPT-6.1 Sol", visibility = "list" },
                    new { slug = "private-model", display_name = "Private", visibility = "hide" },
                    new { slug = "gpt-6.1-luna", display_name = "GPT-6.1 Luna", visibility = "list" },
                    new { slug = "missing-visibility", display_name = "Not Listed" },
                    new { slug = "", display_name = "Invalid", visibility = "list" }
                }
            }));
        });
        var client = new CodexSiwcCatalogClient(new HttpClient(handler));

        var models = await client.GetModelsAsync("catalog-access-secret");

        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Get, captured!.Method);
        Assert.Equal(CodexSiwcCatalogClient.ModelsEndpoint, captured.RequestUri!.ToString());
        Assert.Equal("Bearer", captured.Headers.Authorization!.Scheme);
        Assert.Equal("catalog-access-secret", captured.Headers.Authorization.Parameter);
        Assert.Equal(new[] { "gpt-6.1-sol", "gpt-6.1-luna" }, models.Select(model => model.Id));
        Assert.Equal(new[] { "GPT-6.1 Sol", "GPT-6.1 Luna" }, models.Select(model => model.DisplayName));
    }

    [Fact]
    public void Id_token_fixture_is_signed_with_the_test_rsa_key()
    {
        using var signingKey = RSA.Create(2048);
        var token = CreateIdToken(signingKey, IssuedClientId, Nonce);

        Assert.Equal(3, token.Split('.').Length);
        Assert.DoesNotContain("subject-123", token);
    }

    private static string CreateIdToken(
        RSA signingKey,
        string audience,
        string nonce,
        string[]? additionalAudiences = null,
        string? authorizedParty = null)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = "test-key-1", typ = "JWT" }));
        var now = DateTimeOffset.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["iss"] = "https://auth.openai.com",
            ["aud"] = additionalAudiences is null ? audience : new[] { audience }.Concat(additionalAudiences).ToArray(),
            ["exp"] = now.AddMinutes(10).ToUnixTimeSeconds(),
            ["iat"] = now.AddSeconds(-1).ToUnixTimeSeconds(),
            ["nonce"] = nonce,
            ["sub"] = "subject-123",
            ["email"] = "person@example.test",
            ["name"] = "Gateway User"
        };
        if (authorizedParty is not null) claims["azp"] = authorizedParty;
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signingInput = header + "." + payload;
        var signature = signingKey.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + Base64Url(signature);
    }

    private static string CreateJwks(RSA rsa)
    {
        var parameters = rsa.ExportParameters(false);
        return JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "RSA",
                    kid = "test-key-1",
                    use = "sig",
                    alg = "RS256",
                    n = Base64Url(parameters.Modulus!),
                    e = Base64Url(parameters.Exponent!)
                }
            }
        });
    }

    private static HttpResponseMessage JsonResponse<T>(T body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    private static Dictionary<string, string> ParseQuery(string query)
        => ParseForm(query.TrimStart('?'));

    private static Dictionary<string, string> ParseForm(string value)
        => value.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0].Replace('+', ' ')),
                pair => Uri.UnescapeDataString(pair.Length > 1 ? pair[1].Replace('+', ' ') : string.Empty),
                StringComparer.Ordinal);

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }
}
