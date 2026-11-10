using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Providers.OAuth;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class AntigravityOAuthProviderTests
{
    [Fact]
    public async Task Browser_callback_exchanges_code_resolves_identity_and_project_and_consumes_state_once()
    {
        var seenRequests = new List<(string Url, string Body, string? Authorization)>();
        var handler = new StubHandler(async request =>
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
            seenRequests.Add((request.RequestUri!.AbsoluteUri, body, request.Headers.Authorization?.ToString()));
            return request.RequestUri.AbsolutePath switch
            {
                "/token" => Json("{\"access_token\":\"access-test\",\"refresh_token\":\"refresh-test\",\"expires_in\":3600,\"scope\":\"scope-test\"}"),
                "/userinfo" => Json("{\"id\":\"google-subject\",\"email\":\"person@example.test\",\"name\":\"Test Person\"}"),
                "/v1internal:loadCodeAssist" => Json("{\"cloudaicompanionProject\":{\"id\":\"project-123\"}}"),
                _ => throw new InvalidOperationException($"Unexpected request {request.RequestUri}")
            };
        });
        var store = new InMemoryOAuthLoginTransactionStore();
        var provider = CreateProvider(handler, store);
        var pkce = PkceChallenge.Create();
        const string state = "callback-state";
        var redirect = new Uri("http://127.0.0.1:12345/oauth/callback/");

        var start = await provider.StartLoginAsync(new OAuthLoginOptions("tx-1", redirect, pkce.CodeChallenge, state, pkce.CodeVerifier));
        var query = ParseQuery(start.AuthorizationUri.Query);
        var result = await provider.CompleteLoginAsync(new OAuthCallback(start.TransactionId, "authorization-code", state, null, null));
        var replay = await Assert.ThrowsAsync<OAuthTokenException>(() =>
            provider.CompleteLoginAsync(new OAuthCallback(start.TransactionId, "authorization-code", state, null, null)));

        Assert.Equal(OAuthProviderKind.Antigravity, provider.Kind);
        Assert.False(start.RequiresManualCallback);
        Assert.Equal("callback-state", query["state"]);
        Assert.Equal(pkce.CodeChallenge, query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal("google-subject", result.Identity.SubjectId);
        Assert.Equal("person@example.test", result.Identity.Email);
        Assert.Equal("access-test", result.Tokens.AccessToken);
        Assert.Equal("refresh-test", result.Tokens.RefreshToken);
        Assert.Equal("project-123", result.Metadata!["projectId"]);
        Assert.Contains("code_verifier", seenRequests[0].Body);
        Assert.Contains("authorization-code", seenRequests[0].Body);
        Assert.Equal("oauth_login_transaction_invalid", replay.Code);
        Assert.Equal(3, seenRequests.Count);
        Assert.DoesNotContain("access-test", result.Tokens.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Callback_with_wrong_state_is_denied_without_exchanging_code()
    {
        var calls = 0;
        var provider = CreateProvider(new StubHandler(_ =>
        {
            calls++;
            return Task.FromResult(Json("{}"));
        }), new InMemoryOAuthLoginTransactionStore());
        var pkce = PkceChallenge.Create();
        var start = await provider.StartLoginAsync(new OAuthLoginOptions("tx-state", new Uri("http://127.0.0.1:12345/callback"), pkce.CodeChallenge, "expected-state", pkce.CodeVerifier));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() =>
            provider.CompleteLoginAsync(new OAuthCallback(start.TransactionId, "code", "wrong-state", null, null)));

        Assert.Equal("oauth_state_mismatch", exception.Code);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Refresh_preserves_or_rotates_refresh_token_and_model_discovery_uses_saved_project()
    {
        var calls = new List<(Uri Uri, string Body, string? Authorization)>();
        var handler = new StubHandler(async request =>
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
            calls.Add((request.RequestUri!, body, request.Headers.Authorization?.ToString()));
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                return Json(calls.Count == 1
                    ? "{\"access_token\":\"access-2\",\"expires_in\":1800}"
                    : "{\"access_token\":\"access-3\",\"refresh_token\":\"refresh-3\",\"expires_in\":1800}");
            }
            return Json("""
                {
                  "models": {
                    "models/gemini-2.5-pro": { "displayName": "Gemini 2.5 Pro" },
                    "gemini-2.5-flash": { "displayName": "Gemini 2.5 Flash" }
                  }
                }
                """);
        });
        var client = new AntigravityOAuthClient(new HttpClient(handler), TestOptions());

        var retained = await client.RefreshAsync("old-refresh", "scope-test");
        var rotated = await client.RefreshAsync("old-refresh", "scope-test");
        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-3", new Dictionary<string, string> { ["projectId"] = "project-saved" }));

        Assert.Equal("old-refresh", retained.RefreshToken);
        Assert.Equal("refresh-3", rotated.RefreshToken);
        Assert.Collection(models.OrderBy(model => model.UpstreamModelId),
            model =>
            {
                Assert.Equal("gemini-2.5-flash", model.UpstreamModelId);
                Assert.Equal("Gemini 2.5 Flash", model.DisplayName);
                Assert.True(model.Capabilities.Supports(Capability.TextGeneration));
            },
            model =>
            {
                Assert.Equal("gemini-2.5-pro", model.UpstreamModelId);
                Assert.Equal("Gemini 2.5 Pro", model.DisplayName);
            },
            model =>
            {
                Assert.Equal("gemini-4-argon", model.UpstreamModelId);
                Assert.Equal("Gemini 4 Argon", model.DisplayName);
            },
            model =>
            {
                Assert.Equal("gemini-4-carbon", model.UpstreamModelId);
                Assert.Equal("Gemini 4 Carbon", model.DisplayName);
            });
        Assert.Contains("old-refresh", calls[0].Body);
        Assert.Contains("scope-test", calls[0].Body);
        Assert.Contains("project-saved", calls[2].Body);
        Assert.Equal("Bearer access-3", calls[2].Authorization);
        Assert.DoesNotContain("test-client-secret", TestOptions().ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Project_bootstrap_onboards_only_when_load_code_assist_has_no_project()
    {
        var calls = new List<(string Path, string Body, string? UserAgent)>();
        var handler = new StubHandler(async request =>
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
            calls.Add((request.RequestUri!.AbsolutePath, body, request.Headers.UserAgent.ToString()));
            return request.RequestUri.AbsolutePath switch
            {
                "/v1internal:loadCodeAssist" => Json("{\"allowedTiers\":[{\"id\":\"paid-tier\"},{\"id\":\"free-tier\",\"isDefault\":true}]}"),
                "/v1internal:onboardUser" => Json("{\"done\":true,\"response\":{\"cloudaicompanionProject\":{\"id\":\"onboarded-project\"}}}"),
                _ => throw new InvalidOperationException($"Unexpected request {request.RequestUri}")
            };
        });
        var client = new AntigravityOAuthClient(new HttpClient(handler), TestOptions() with
        {
            OnboardMaxAttempts = 1,
            OnboardPollInterval = TimeSpan.Zero
        });

        var projectId = await client.DiscoverProjectIdAsync("access-token");

        Assert.Equal("onboarded-project", projectId);
        Assert.Equal(2, calls.Count);
        Assert.Contains("free-tier", calls[1].Body);
        Assert.Equal("antigravity/hub/test google-api-nodejs-client/test", calls[1].UserAgent);
        using var onboard = JsonDocument.Parse(calls[1].Body);
        Assert.Equal("free-tier", onboard.RootElement.GetProperty("tier_id").GetString());
        Assert.Equal("ANTIGRAVITY", onboard.RootElement.GetProperty("metadata").GetProperty("ide_type").GetString());
    }


    [Fact]
    public async Task Model_discovery_includes_gemini_4_presets_and_preserves_custom_upstream_metadata()
    {
        var handler = new StubHandler(_ => Task.FromResult(Json("""
            {
              "models": {
                "gemini-4-carbon": { "displayName": "Custom Gemini 4 Carbon From Upstream" }
              }
            }
            """)));
        var client = new AntigravityOAuthClient(new HttpClient(handler), TestOptions());

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-token", new Dictionary<string, string> { ["projectId"] = "project-1" }));

        var byId = models.ToDictionary(model => model.UpstreamModelId, StringComparer.OrdinalIgnoreCase);
        Assert.True(byId.ContainsKey("gemini-4-carbon"));
        Assert.Equal("Custom Gemini 4 Carbon From Upstream", byId["gemini-4-carbon"].DisplayName);

        Assert.True(byId.ContainsKey("gemini-4-argon"));
        Assert.Equal("Gemini 4 Argon", byId["gemini-4-argon"].DisplayName);

        Assert.True(byId.ContainsKey("gemini-2.5-pro"));
        Assert.True(byId.ContainsKey("gemini-2.5-flash"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"models\":{}}")]
    [InlineData("{\"currentTier\":{\"id\":\"free-tier\"},\"webSearchModelIds\":[]}")]
    public async Task Empty_catalog_variants_include_known_models(string payload)
    {
        var handler = new StubHandler(_ => Task.FromResult(Json(payload)));
        var client = new AntigravityOAuthClient(new HttpClient(handler), TestOptions());
        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-token", new Dictionary<string, string> { ["projectId"] = "project-1" }));
        Assert.Contains(models, model => model.UpstreamModelId == "gemini-4-argon");
        Assert.Equal(AntigravityOAuthClient.DefaultKnownModels.Count, models.Count);
    }

    private static AntigravityOAuthProvider CreateProvider(HttpMessageHandler handler, IOAuthLoginTransactionStore store)
        => new(new AntigravityOAuthClient(new HttpClient(handler), TestOptions()), store);

    private static AntigravityOAuthOptions TestOptions()
        => AntigravityOAuthOptions.CreateDefault() with
        {
            AuthorizationEndpoint = new Uri("https://auth.example.test/authorize"),
            TokenEndpoint = new Uri("https://auth.example.test/token"),
            UserInfoEndpoint = new Uri("https://auth.example.test/userinfo"),
            LoadCodeAssistEndpoint = new Uri("https://api.example.test/v1internal:loadCodeAssist"),
            OnboardUserEndpoint = new Uri("https://daily.example.test/v1internal:onboardUser"),
            ModelCatalogEndpoint = new Uri("https://api.example.test/v1internal:fetchAvailableModels"),
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            Scope = "scope-test",
            UserAgent = "antigravity/hub/test",
            OnboardUserAgent = "antigravity/hub/test google-api-nodejs-client/test",
            GoogleApiClient = "test-api-client",
            OnboardPollInterval = TimeSpan.Zero,
            OnboardMaxAttempts = 1
        };

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static Dictionary<string, string> ParseQuery(string query)
        => query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => Uri.UnescapeDataString(part[0]), part => Uri.UnescapeDataString(part.ElementAtOrDefault(1) ?? string.Empty), StringComparer.Ordinal);

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
