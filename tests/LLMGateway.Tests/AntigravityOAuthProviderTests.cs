using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Providers.OAuth;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class AntigravityOAuthProviderTests
{
    [Theory]
    [InlineData("low", ReasoningEffort.Low)]
    [InlineData("medium", ReasoningEffort.Medium)]
    [InlineData("high", ReasoningEffort.High)]
    [InlineData("xhigh", ReasoningEffort.XHigh)]
    public async Task Default_catalog_uses_official_cli_host_and_preserves_hydrogen_metadata(string tier, ReasoningEffort effort)
    {
        var id = "gemini-4-hydrogen-" + tier;
        var handler = new StubHandler(async request =>
        {
            Assert.Equal("https://daily-cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer access-token", request.Headers.Authorization!.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("project-1", body.RootElement.GetProperty("project").GetString());
            // Only the fields needed by the gateway from the live CLI catalog; no experiment payloads.
            return Json(JsonSerializer.Serialize(new
            {
                models = new Dictionary<string, object>
                {
                    [id] = new
                    {
                        displayName = "Gemini 4 Hydrogen (" + tier + ")",
                        supportsThinking = true,
                        supportsImages = true,
                        supportsVideo = true,
                        maxTokens = 1048576,
                        maxOutputTokens = 262144
                    }
                }
            }));
        });
        var client = new AntigravityOAuthClient(new HttpClient(handler), AntigravityOAuthOptions.CreateDefault());

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-token", new Dictionary<string, string> { ["projectId"] = "project-1" }));

        var model = Assert.Single(models);
        Assert.Equal(id, model.UpstreamModelId);
        Assert.Equal("Gemini 4 Hydrogen (" + tier + ")", model.DisplayName);
        Assert.Equal([effort], model.ReasoningEfforts);
        Assert.True(model.Capabilities.Supports(Capability.Reasoning));
        Assert.True(model.Capabilities.Supports(Capability.Vision));
        Assert.True(model.Capabilities.Supports(Capability.Video));
        using var metadata = JsonDocument.Parse(model.MetadataJson);
        Assert.Equal(1048576, metadata.RootElement.GetProperty("maxTokens").GetInt64());
        Assert.Equal(262144, metadata.RootElement.GetProperty("maxOutputTokens").GetInt64());
    }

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
        // The catalog is reported exactly as upstream returned it, with nothing merged in.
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
    public async Task Model_discovery_reports_only_catalog_entries_and_derives_capabilities_from_upstream_metadata()
    {
        // Shaped after a live fetchAvailableModels response: reasoning tiers arrive as separate
        // requestable ids, and each entry carries its own capability flags.
        var handler = new StubHandler(_ => Task.FromResult(Json("""
            {
              "models": {
                "gemini-4-argon-medium": {
                  "displayName": "Gemini 4 Argon (Medium)",
                  "supportsImages": true,
                  "supportsVideo": true,
                  "supportsThinking": true,
                  "thinkingLevel": 2,
                  "maxTokens": 1048576,
                  "maxOutputTokens": 65536,
                  "apiProvider": "API_PROVIDER_GOOGLE_GEMINI"
                },
                "gemini-2.5-pro": {
                  "displayName": "Gemini 2.5 Pro",
                  "supportsImages": true,
                  "supportsThinking": true,
                  "maxOutputTokens": 65535
                },
                "tab_flash_lite_preview": {
                  "maxTokens": 16384,
                  "maxOutputTokens": 4096
                }
              },
              "defaultAgentModelId": "gemini-4-argon-medium"
            }
            """)));
        var client = new AntigravityOAuthClient(new HttpClient(handler), TestOptions());

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-token", new Dictionary<string, string> { ["projectId"] = "project-1" }));

        var byId = models.ToDictionary(model => model.UpstreamModelId, StringComparer.OrdinalIgnoreCase);

        // Exactly the three upstream entries. No preset is merged in, so a model the account cannot
        // request never appears in the gateway catalog.
        Assert.Equal(3, byId.Count);
        Assert.False(byId.ContainsKey("gemini-4-argon"));
        Assert.False(byId.ContainsKey("gemini-4-carbon"));

        var argon = byId["gemini-4-argon-medium"];
        Assert.Equal("Gemini 4 Argon (Medium)", argon.DisplayName);
        Assert.True(argon.Capabilities.Supports(Capability.Reasoning));
        Assert.True(argon.Capabilities.Supports(Capability.Vision));
        Assert.True(argon.Capabilities.Supports(Capability.Video));

        // Each id advertises only the tier its own id carries; the sibling tiers stay separate models.
        Assert.Equal([ReasoningEffort.Medium], argon.ReasoningEfforts);

        using var argonMetadata = JsonDocument.Parse(argon.MetadataJson);
        Assert.Equal(1048576, argonMetadata.RootElement.GetProperty("maxTokens").GetInt64());
        Assert.Equal(65536, argonMetadata.RootElement.GetProperty("maxOutputTokens").GetInt64());
        Assert.Equal("API_PROVIDER_GOOGLE_GEMINI", argonMetadata.RootElement.GetProperty("apiProvider").GetString());

        // A tier-less model that thinks by default keeps reasoning support without inventing efforts.
        var pro = byId["gemini-2.5-pro"];
        Assert.True(pro.Capabilities.Supports(Capability.Reasoning));
        Assert.Null(pro.ReasoningEfforts);
        Assert.False(pro.Capabilities.Supports(Capability.Video));

        // An entry with no capability flags claims nothing beyond text generation.
        var tab = byId["tab_flash_lite_preview"];
        Assert.True(tab.Capabilities.Supports(Capability.TextGeneration));
        Assert.False(tab.Capabilities.Supports(Capability.Reasoning));
        Assert.False(tab.Capabilities.Supports(Capability.Vision));
        Assert.Null(tab.ReasoningEfforts);
    }

    [Fact]
    public async Task Model_discovery_advertises_current_client_version_while_generation_fingerprint_is_untouched()
    {
        string? catalogUserAgent = null;
        var handler = new StubHandler(request =>
        {
            catalogUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(Json("""{ "models": { "gemini-4-argon-high": { "displayName": "Gemini 4 Argon (High)" } } }"""));
        });

        // Upstream hides newer model series behind the advertised client version, so discovery must
        // carry the freshly resolved version rather than the constant baked into the defaults.
        var client = new AntigravityOAuthClient(
            new HttpClient(handler),
            AntigravityOAuthOptions.CreateDefault(),
            new AntigravityClientVersionProvider(new HttpClient(new StubHandler(_ =>
                Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("version: 9.9.9\nfiles:\n  - url: https://example.test/Antigravity.zip\n")
                })))));

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-token", new Dictionary<string, string> { ["projectId"] = "project-1" }));

        Assert.Equal("antigravity/hub/9.9.9 windows/x64", catalogUserAgent);
        Assert.Single(models);
        Assert.Equal("antigravity/hub/3.0.0 windows/amd64", AntigravityOAuthOptions.CreateDefault().UserAgent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_discovery_keeps_last_known_version_when_the_manifest_is_unreachable(bool timeout)
    {
        string? catalogUserAgent = null;
        var handler = new StubHandler(request =>
        {
            catalogUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(Json("""{ "models": {} }"""));
        });

        var unreachable = new AntigravityClientVersionProvider(new HttpClient(new ThrowingHandler(timeout)));
        var client = new AntigravityOAuthClient(new HttpClient(handler), AntigravityOAuthOptions.CreateDefault(), unreachable);

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-token", new Dictionary<string, string> { ["projectId"] = "project-1" }));

        // A dead manifest host degrades to the bundled floor instead of failing discovery outright.
        Assert.Equal($"antigravity/hub/{AntigravityFingerprints.DefaultClientVersion} windows/x64", catalogUserAgent);
        Assert.Empty(models);
        Assert.Equal(AntigravityFingerprints.DefaultClientVersion, unreachable.CurrentVersion);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"models\":{}}")]
    [InlineData("{\"currentTier\":{\"id\":\"free-tier\"},\"webSearchModelIds\":[]}")]
    public async Task Empty_catalog_variants_return_no_models(string payload)
    {
        var handler = new StubHandler(_ => Task.FromResult(Json(payload)));
        var client = new AntigravityOAuthClient(new HttpClient(handler), TestOptions());
        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-1", null, "access-token", new Dictionary<string, string> { ["projectId"] = "project-1" }));
        Assert.Empty(models);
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

    private sealed class ThrowingHandler(bool timeout = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(timeout
                ? new TaskCanceledException("manifest timeout")
                : new HttpRequestException("manifest host unreachable"));
    }
}
