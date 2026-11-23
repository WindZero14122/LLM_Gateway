using System.Net;
using System.Net.Http.Json;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexOAuthClientTests
{
    [Fact]
    public void BuiltInCodexCompatibilityProfile_UsesCurrentClientVersion()
    {
        Assert.Equal("0.169.1", CodexOAuthDefaults.ClientVersion);
        Assert.Equal("codex_cli_rs/0.169.1", CodexOAuthDefaults.UserAgent);
        Assert.Equal(CodexOAuthDefaults.ClientVersion, CodexOAuthDefaults.ModelsClientVersion);
    }

    [Fact]
    public async Task Direct_catalog_uses_explicit_advanced_profile_version_and_user_agent()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[{\"id\":\"gpt-6.1-sol\",\"name\":\"GPT-6.1 Sol\"}]}", Encoding.UTF8, "application/json")
            };
        });
        var options = CodexOAuthOptions.Create(
            CodexOAuthDefaults.AuthorizationEndpoint,
            CodexOAuthDefaults.TokenEndpoint,
            CodexOAuthDefaults.ClientId);
        var profile = CodexCompatibilityProfile.Create(
            new Uri("https://chatgpt.example/backend-api/codex/responses"),
            "custom-originator",
            "custom-codex-agent/9.8.7",
            clientVersion: "9.8.7");
        var client = new CodexOAuthClient(
            new HttpClient(handler),
            new FixedCodexConfigurationAccessor(options, profile));

        var model = Assert.Single(await client.DiscoverCodexModelsAsync(new OAuthAccountContext(
            "account-id", null, "legacy-token", new Dictionary<string, string> { ["chatgptAccountId"] = "chatgpt-account" })));

        Assert.Equal("gpt-6.1-sol", model.UpstreamModelId);
        Assert.Equal("https://chatgpt.example/backend-api/codex/models?client_version=9.8.7", captured!.RequestUri!.AbsoluteUri);
        Assert.Contains("9.8.7", captured.Headers.GetValues("Version"));
        Assert.Contains("custom-codex-agent/9.8.7", captured.Headers.GetValues("User-Agent"));
        Assert.Contains("custom-originator", captured.Headers.GetValues("originator"));
        Assert.Equal("Bearer", captured.Headers.Authorization!.Scheme);
        Assert.Equal("legacy-token", captured.Headers.Authorization.Parameter);
    }

    [Fact]
    public void Authorization_uri_contains_pkce_and_state_without_secrets_in_path()
    {
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client-id", scope: "openid");
        var client = new CodexOAuthClient(new HttpClient(), options);
        var uri = client.BuildAuthorizationUri("state-value", "challenge-value", CodexOAuthDefaults.CreateBrowserCallbackUri(CodexOAuthDefaults.BrowserCallbackPort));

        Assert.Contains("code_challenge=challenge-value", uri.Query);
        Assert.Contains("state=state-value", uri.Query);
        Assert.Contains("code_challenge_method=S256", uri.Query);
        Assert.Contains("redirect_uri=http%3A%2F%2Flocalhost%3A1455%2Fauth%2Fcallback", uri.Query);
        Assert.Contains("id_token_add_organizations=true", uri.Query);
        Assert.Contains("codex_cli_simplified_flow=true", uri.Query);
        Assert.Contains("originator=codex_cli_rs", uri.Query);
        Assert.DoesNotContain("client-secret", uri.Query);
    }

    [Fact]
    public void Browser_callback_uri_matches_the_registered_codex_shape()
    {
        var uri = CodexOAuthDefaults.CreateBrowserCallbackUri(CodexOAuthDefaults.BrowserCallbackPort);

        Assert.Equal("http", uri.Scheme);
        Assert.Equal("localhost", uri.Host);
        Assert.Equal(1455, uri.Port);
        Assert.Equal("/auth/callback", uri.AbsolutePath);
    }

    [Fact]
    public async Task Identity_is_read_from_codex_id_token_without_user_info_endpoint()
    {
        var options = CodexOAuthOptions.Create(
            CodexOAuthDefaults.AuthorizationEndpoint,
            CodexOAuthDefaults.TokenEndpoint,
            CodexOAuthDefaults.ClientId);
        var client = new CodexOAuthClient(new HttpClient(), options);
        var idToken = Jwt("{\"sub\":\"subject\",\"email\":\"user@example.test\",\"name\":\"Codex User\",\"https://api.openai.com/auth\":{\"chatgpt_account_id\":\"acct-123\"}}");
        var tokens = new OAuthTokenSet(
            "not-a-jwt",
            "refresh",
            idToken,
            "Bearer",
            DateTimeOffset.UtcNow.AddHours(1),
            CodexOAuthDefaults.Scope);

        var identity = await client.GetIdentityAsync(tokens);

        Assert.Equal("subject", identity.SubjectId);
        Assert.Equal("user@example.test", identity.Email);
        Assert.Equal("Codex User", identity.DisplayName);
        Assert.Equal("acct-123", identity.AccountId);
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

    [Fact]
    public async Task Discover_models_uses_oauth_account_catalog_and_maps_visible_models_in_server_order()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    models = new object[]
                    {
                        new
                        {
                            slug = "gpt-codex",
                            display_name = "GPT Codex",
                            supported_in_api = true,
                            visibility = "list",
                            supported_reasoning_levels = new[] { new { effort = "low" }, new { effort = "high" } }
                        },
                        new
                        {
                            slug = "gpt-6.1-sol",
                            display_name = "GPT-6.1 Sol",
                            visibility = "list",
                            supported_reasoning_levels = new[]
                            {
                                new { effort = "low" }, new { effort = "medium" }, new { effort = "high" },
                                new { effort = "xhigh" }, new { effort = "max" }
                            }
                        },
                        new
                        {
                            slug = "hidden-model",
                            display_name = "Hidden",
                            supported_in_api = false
                        },
                        new
                        {
                            slug = "private-model",
                            display_name = "Private",
                            visibility = "hide",
                            supported_in_api = true
                        }
                    }
                })
            };
        });
        var options = CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId);
        var profile = CodexCompatibilityProfile.Create(
            CodexOAuthDefaults.ResponsesEndpoint,
            CodexOAuthDefaults.Originator,
            CodexOAuthDefaults.UserAgent,
            clientVersion: CodexOAuthDefaults.ClientVersion);
        var client = new CodexOAuthClient(
            new HttpClient(handler),
            new FixedCodexConfigurationAccessor(options, profile));

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-id",
            null,
            "access-token",
            new Dictionary<string, string> { ["chatgptAccountId"] = "chatgpt-account" }));

        Assert.Equal(2, models.Count);
        Assert.Equal("gpt-codex", models[0].UpstreamModelId);
        Assert.Equal("GPT Codex", models[0].DisplayName);
        Assert.Equal(CapabilityState.Supported, models[0].Capabilities[Capability.Reasoning]);
        Assert.Contains(ReasoningEffort.Low, models[0].ReasoningEfforts!);
        Assert.Contains(ReasoningEffort.High, models[0].ReasoningEfforts!);
        Assert.Equal("gpt-6.1-sol", models[1].UpstreamModelId);
        Assert.Equal("GPT-6.1 Sol", models[1].DisplayName);
        Assert.Equal(5, models[1].ReasoningEfforts!.Count);
        Assert.DoesNotContain(models, model => model.UpstreamModelId == "hidden-model");
        Assert.DoesNotContain(models, model => model.UpstreamModelId == "private-model");
        Assert.NotNull(captured);
        Assert.Equal("https", captured!.RequestUri!.Scheme);
        Assert.Equal("api.openai.com", captured.RequestUri.Host);
        Assert.Equal("/v1/models", captured.RequestUri.AbsolutePath);
        Assert.Empty(captured.RequestUri.Query);
        Assert.Equal("Bearer", captured.Headers.Authorization!.Scheme);
        Assert.Equal("access-token", captured.Headers.Authorization.Parameter);
        Assert.False(captured.Headers.Contains("Version"));
        Assert.False(captured.Headers.Contains("ChatGPT-Account-Id"));
        Assert.Contains(captured.Headers.Accept, header => header.MediaType == "application/json");
        Assert.Equal("https://chatgpt.com/backend-api/codex/responses", CodexOAuthDefaults.ResponsesEndpoint.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Discover_models_falls_back_to_v0332_codex_catalog_on_siwc_auth_failure(HttpStatusCode siwcStatus)
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new StubHandler(request =>
        {
            requests.Add(request);
            return request.RequestUri!.AbsolutePath == "/v1/models"
                ? new HttpResponseMessage(siwcStatus)
                {
                    Content = new StringContent("{\"error\":\"sensitive-token-detail\"}", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "data": [
                        { "id": "gpt-6.1-sol", "name": "GPT-6.1 Sol", "visibility": "list", "supported_in_api": true,
                          "supported_reasoning_levels": [{ "effort": "low" }, { "effort": "high" }] },
                        { "slug": "legacy-hidden", "display_name": "Legacy Hidden", "visibility": "hide", "supported_in_api": false }
                      ]
                    }
                    """, Encoding.UTF8, "application/json")
                };
        });
        var options = CodexOAuthOptions.Create(
            CodexOAuthDefaults.AuthorizationEndpoint,
            CodexOAuthDefaults.TokenEndpoint,
            CodexOAuthDefaults.ClientId);
        var profile = CodexCompatibilityProfile.Create(
            CodexOAuthDefaults.ResponsesEndpoint,
            CodexOAuthDefaults.Originator,
            CodexOAuthDefaults.UserAgent,
            clientVersion: CodexOAuthDefaults.ClientVersion);
        var client = new CodexOAuthClient(
            new HttpClient(handler),
            new FixedCodexConfigurationAccessor(options, profile));

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-id",
            null,
            "access-token",
            new Dictionary<string, string> { ["chatgptAccountId"] = "chatgpt-account" }));

        Assert.Equal(2, requests.Count);
        Assert.Equal("https://api.openai.com/v1/models", requests[0].RequestUri!.ToString());
        var legacyRequest = requests[1];
        Assert.Equal("https", legacyRequest.RequestUri!.Scheme);
        Assert.Equal("chatgpt.com", legacyRequest.RequestUri.Host);
        Assert.Equal("/backend-api/codex/models", legacyRequest.RequestUri.AbsolutePath);
        Assert.Contains("client_version=" + CodexOAuthDefaults.ClientVersion, legacyRequest.RequestUri.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer", legacyRequest.Headers.Authorization!.Scheme);
        Assert.Equal("access-token", legacyRequest.Headers.Authorization.Parameter);
        Assert.Contains("chatgpt-account", legacyRequest.Headers.GetValues("ChatGPT-Account-Id"));
        Assert.Contains(CodexOAuthDefaults.Originator, legacyRequest.Headers.GetValues("originator"));
        Assert.Contains(CodexOAuthDefaults.UserAgent, legacyRequest.Headers.GetValues("User-Agent"));
        Assert.Contains(CodexOAuthDefaults.ClientVersion, legacyRequest.Headers.GetValues("Version"));
        Assert.Contains(CodexOAuthDefaults.ResponsesBeta, legacyRequest.Headers.GetValues("OpenAI-Beta"));
        Assert.True(legacyRequest.Headers.Contains("x-client-request-id"));
        Assert.Equal(2, models.Count);
        Assert.Equal("gpt-6.1-sol", models[0].UpstreamModelId);
        Assert.Equal("GPT-6.1 Sol", models[0].DisplayName);
        Assert.Equal("legacy-hidden", models[1].UpstreamModelId);
        Assert.DoesNotContain("sensitive-token-detail", string.Join(" ", models.Select(model => model.MetadataJson)));
    }

    [Fact]
    public async Task Discover_models_keeps_fallback_failure_sanitized()
    {
        var requestCount = 0;
        var handler = new StubHandler(request =>
        {
            requestCount++;
            return requestCount == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"error\":\"primary-secret\"}")
                }
                : new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("{\"error\":\"fallback-secret\"}")
                };
        });
        var client = new CodexOAuthClient(
            new HttpClient(handler),
            CodexOAuthOptions.Create(
                CodexOAuthDefaults.AuthorizationEndpoint,
                CodexOAuthDefaults.TokenEndpoint,
                CodexOAuthDefaults.ClientId));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => client.DiscoverModelsAsync(
            new OAuthAccountContext("account-id", null, "access-token")));

        Assert.Equal(2, requestCount);
        Assert.Equal("codex_models_http_403", exception.Code);
        Assert.DoesNotContain("primary-secret", exception.Message);
        Assert.DoesNotContain("fallback-secret", exception.Message);
        Assert.DoesNotContain("access-token", exception.Message);
    }

    [Fact]
    public async Task Discover_models_with_no_valid_visible_entries_returns_empty_catalog()
    {
        var handler = new StubHandler(request =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    models = new object[]
                    {
                        new
                        {
                            slug = "hidden-model",
                            display_name = "Hidden",
                            visibility = "hide"
                        },
                        new { display_name = "Missing slug", visibility = "list" },
                        new { slug = "missing-visibility", display_name = "No visibility" }
                    }
                })
            };
        });
        var options = CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId);
        var profile = CodexCompatibilityProfile.Create(
            CodexOAuthDefaults.ResponsesEndpoint,
            CodexOAuthDefaults.Originator,
            CodexOAuthDefaults.UserAgent);
        var client = new CodexOAuthClient(new HttpClient(handler), new FixedCodexConfigurationAccessor(options, profile));

        var models = await client.DiscoverModelsAsync(new OAuthAccountContext(
            "account-id",
            null,
            "test-account-access-token"));

        Assert.Empty(models);
    }

    [Fact]
    public async Task Discover_models_maps_non_success_to_sanitized_oauth_error()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = JsonContent.Create(new { error = "token-secret-must-not-leak" })
        });
        var options = CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId);
        var profile = CodexCompatibilityProfile.Create(
            CodexOAuthDefaults.ResponsesEndpoint,
            CodexOAuthDefaults.Originator,
            CodexOAuthDefaults.UserAgent);
        var client = new CodexOAuthClient(new HttpClient(handler), new FixedCodexConfigurationAccessor(options, profile));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => client.DiscoverModelsAsync(
            new OAuthAccountContext("account-id", null, "access-token")));

        Assert.Equal("codex_models_http_401", exception.Code);
        Assert.DoesNotContain("token-secret-must-not-leak", exception.Message);
    }

    [Fact]
    public async Task Usage_reads_rate_limit_windows_credits_and_account_header()
    {
        HttpRequestMessage? captured = null;
        var reset = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        var handler = new StubHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""
                {
                  "rate_limit": {
                    "limit_id": "codex",
                    "plan_type": "plus",
                    "primary_window": { "used_percent": 25, "window_duration_seconds": 18000, "reset_at": {{reset}} },
                    "secondary_window": { "used_percent": "12.5", "window_minutes": 10080, "resets_at": {{reset + 1000}} }
                  },
                  "credits": { "has_credits": true, "unlimited": false, "balance": "$12.34" }
                }
                """, Encoding.UTF8, "application/json")
            };
        });
        var options = CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId);
        var client = new CodexOAuthClient(new HttpClient(handler), options);

        var snapshot = await client.GetUsageAsync(new OAuthAccountContext(
            "account-id",
            new OAuthIdentity("subject", "user@example.test", "User", "identity-account"),
            "access-token",
            new Dictionary<string, string> { ["chatgptAccountId"] = "header-account" }));

        Assert.Equal("codex", snapshot.LimitId);
        Assert.Equal("plus", snapshot.PlanType);
        Assert.Equal(25m, snapshot.Primary!.UsedPercent);
        Assert.Equal(300, snapshot.Primary.WindowMinutes);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset), snapshot.Primary.ResetsAtUtc);
        Assert.Equal(12.5m, snapshot.Secondary!.UsedPercent);
        Assert.Equal(87.5m, snapshot.Secondary.RemainingPercent);
        Assert.Equal("$12.34", snapshot.Credits!.Balance);
        Assert.NotNull(captured);
        Assert.Equal("access-token", captured!.Headers.Authorization!.Parameter);
        Assert.Contains("header-account", captured.Headers.GetValues("ChatGPT-Account-Id"));
        Assert.Contains("codex_cli_rs", captured.Headers.GetValues("originator"));
    }

    [Fact]
    public async Task Usage_accepts_camel_case_primary_and_secondary_windows()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {
              "rateLimits": {
                "limitId": "codex",
                "planType": "pro",
                "primary": { "usedPercent": 4, "windowDurationMins": 300, "resetsAt": 1770000000 },
                "secondary": { "usedPercent": 8, "windowDurationMins": 10080, "resetsAt": 1771000000 }
              }
            }
            """, Encoding.UTF8, "application/json")
        });
        var client = new CodexOAuthClient(
            new HttpClient(handler),
            CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId));

        var snapshot = await client.GetUsageAsync(new OAuthAccountContext("account-id", null, "access-token"));

        Assert.Equal("pro", snapshot.PlanType);
        Assert.Equal(4m, snapshot.Primary!.UsedPercent);
        Assert.Equal(300, snapshot.Primary.WindowMinutes);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1770000000), snapshot.Primary.ResetsAtUtc);
        Assert.Equal(8m, snapshot.Secondary!.UsedPercent);
    }

    [Fact]
    public async Task Usage_maps_http_failure_without_exposing_response_body()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("token-secret-must-not-leak")
        });
        var client = new CodexOAuthClient(
            new HttpClient(handler),
            CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() =>
            client.GetUsageAsync(new OAuthAccountContext("account-id", null, "access-token")));

        Assert.Equal("codex_usage_http_401", exception.Code);
        Assert.DoesNotContain("token-secret", exception.Message);
    }

    [Fact]
    public async Task Usage_rejects_unrecognized_json_with_stable_error()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"unexpected\":true}", Encoding.UTF8, "application/json")
        });
        var client = new CodexOAuthClient(
            new HttpClient(handler),
            CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() =>
            client.GetUsageAsync(new OAuthAccountContext("account-id", null, "access-token")));

        Assert.Equal("codex_usage_response_invalid", exception.Code);
    }

    [Fact]
    public async Task Device_code_flow_parses_instructions_and_polls_until_authorized()
    {
        var tokenPolls = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        device_code = "device-secret",
                        user_code = "ABCD-1234",
                        verification_uri = "https://auth.example/device",
                        verification_uri_complete = "https://auth.example/device?user_code=ABCD-1234",
                        expires_in = 30,
                        interval = 1
                    })
                };
            }

            tokenPolls++;
            return tokenPolls == 1
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "authorization_pending" }) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "access", refresh_token = "refresh", expires_in = 3600 }) };
        });
        var options = CodexOAuthOptions.Create(
            new Uri("https://auth.example/authorize"),
            new Uri("https://auth.example/token"),
            "client-id",
            deviceAuthorizationEndpoint: new Uri("https://auth.example/device"));
        var client = new CodexOAuthClient(new HttpClient(handler), options);

        var instructions = await client.StartDeviceAuthorizationAsync();
        var tokens = await client.PollDeviceCodeAsync(instructions);

        Assert.Equal("ABCD-1234", instructions.UserCode);
        Assert.Equal(new Uri("https://auth.example/device"), instructions.VerificationUri);
        Assert.Equal(new Uri("https://auth.example/device?user_code=ABCD-1234"), instructions.VerificationUriComplete);
        Assert.Equal("access", tokens.AccessToken);
        Assert.Equal(2, tokenPolls);
    }

    [Fact]
    public async Task Device_code_slow_down_is_retried_with_backoff_without_leaking_device_code()
    {
        var tokenPolls = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        device_code = "device-secret",
                        user_code = "ABCD-1234",
                        verification_uri = "https://auth.example/device",
                        expires_in = 30,
                        interval = 0
                    })
                };
            }

            tokenPolls++;
            return tokenPolls == 1
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "slow_down" }) }
                : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "access_denied", device_code = "device-secret" }) };
        });
        var options = CodexOAuthOptions.Create(
            new Uri("https://auth.example/authorize"),
            new Uri("https://auth.example/token"),
            "client-id",
            deviceAuthorizationEndpoint: new Uri("https://auth.example/device"));
        var client = new CodexOAuthClient(new HttpClient(handler), options);
        var instructions = await client.StartDeviceAuthorizationAsync();

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => client.PollDeviceCodeAsync(instructions));

        Assert.Equal("access_denied", exception.Code);
        Assert.DoesNotContain("device-secret", exception.Message);
        Assert.Equal(2, tokenPolls);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private static string Jwt(string payload)
        => "eyJhbGciOiJub25lIn0." +
           Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
               .TrimEnd('=')
               .Replace('+', '-')
               .Replace('/', '_') +
           ".signature";
}
