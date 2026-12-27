using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ZstdSharp;

namespace LLMGateway.Tests;

/// <summary>
/// The gateway accepts a local Codex client's ChatGPT token only when the
/// opt-in setting is on, and never in place of a wrong account header.
/// </summary>
public sealed class CodexClientTokenAuthenticationTests : IAsyncLifetime
{
    private const string RawLocalApiKey = "sk-local-auth-test";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-codex-token-" + Guid.NewGuid().ToString("N"));
    private LocalAppDataDirectoryProvider _directories = null!;
    private SqliteGatewayConfigurationRepository _configurationRepository = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly string _trustedToken = CodexClientTokenFactory.Create();
    private SqliteOAuthCredentialRepository _oauthRepository = null!;
    private RecordingCodexExecutor _executor = null!;
    private readonly StatisticsDiscovery _discovery = new();

    public async Task InitializeAsync()
    {
        _directories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        _configurationRepository = new SqliteGatewayConfigurationRepository(_directories);
        await _configurationRepository.InitializeAsync();
        await _configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "auth-test-key",
            "Authentication tests",
            LocalApiKey.ComputeSecretHash(RawLocalApiKey),
            true,
            DateTime.UtcNow,
            null));
        await _configurationRepository.SetAppSettingAsync("Codex.AcceptClientToken", "true");
        await _configurationRepository.UpsertProviderAsync(new StoredProvider("auth-provider", "Auth test", "", "", true, 0, Kind: ProviderKind.CodexOAuth));
        await _configurationRepository.UpsertProviderModelAsync(new StoredProviderModel("auth-model", "auth-provider", "gpt-test", "GPT test", "{}", true, 0));
        _oauthRepository = new SqliteOAuthCredentialRepository(_directories);
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var account = new OAuthAccount(CodexClientTokenFactory.AccountId, "auth-provider", OAuthProviderKind.Codex,
            "Test", null, null, true, OAuthAccountState.Ready, expires, null, null, null, null, null, "{}");
        await _oauthRepository.SaveAsync(account, new OAuthCredential(account.Id, new OAuthSecretProtector().Protect(_trustedToken),
            null, null, "Bearer", expires, null, 1));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _directories);
        _executor = new RecordingCodexExecutor();
        _app.Use(async (context, next) =>
        {
            var services = context.RequestServices;
            context.RequestServices = new ExecutorOverrideServiceProvider(services, _executor, _discovery);
            try { await next(); }
            finally { context.RequestServices = services; }
        });
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task A_codex_client_token_authenticates_the_responses_endpoint()
    {
        // Authentication comes first, so reaching the model lookup proves the
        // token was accepted; an empty catalog then answers 404, not 401.
        var response = await PostResponsesAsync(_trustedToken, CodexClientTokenFactory.AccountId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("model_not_found", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/admin/oauth/codex/configuration")]
    [InlineData("/admin/oauth/workbuddy/status")]
    [InlineData("/admin/oauth/antigravity/status")]
    [InlineData("/admin/oauth/antigravity/usage")]
    [InlineData("/admin/providers/auth-provider/balance")]
    public async Task Inference_credentials_are_not_accepted_for_admin_reads(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _trustedToken);
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task An_oversized_codex_client_request_over_64_mib_returns_a_non_recoverable_413()
    {
        const long maxRequestBodyBytes = ResponsesRequestBodyBudget.CodexLimitBytes;
        var (statusCode, error) = await ResponsesOversizeTestSupport.SendOversizedAsync(
            _app.Services, "Bearer " + _trustedToken, CodexClientTokenFactory.AccountId, maxRequestBodyBytes + 1);

        Assert.Equal((int)HttpStatusCode.RequestEntityTooLarge, statusCode);
        Assert.Equal("request_too_large", error.GetProperty("code").GetString());
        var details = error.GetProperty("details");
        Assert.Equal("request_too_large", details.GetProperty("gateway_code").GetString());
        Assert.Equal(maxRequestBodyBytes, details.GetProperty("limit_bytes").GetInt64());
        Assert.Equal(maxRequestBodyBytes + 1, details.GetProperty("observed_bytes_lower_bound").GetInt64());
        Assert.Equal("content_length", details.GetProperty("failure_phase").GetString());
        Assert.False(details.GetProperty("retry_after_compaction").GetBoolean());
    }

    [Fact]
    public async Task Chunked_codex_request_over_64_mib_returns_structured_413()
    {
        const int chunkSize = 1024 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ChunkedZeroContent(chunkSize, ResponsesRequestBodyBudget.CodexLimitBytes + 1)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _trustedToken);
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);
        Assert.Null(request.Content.Headers.ContentLength);

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var document = JsonDocument.Parse(responseBody);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal("request_too_large", error.GetProperty("code").GetString());
        var details = error.GetProperty("details");
        Assert.Equal("request_too_large", details.GetProperty("gateway_code").GetString());
        Assert.Equal(ResponsesRequestBodyBudget.CodexLimitBytes, details.GetProperty("limit_bytes").GetInt64());
        Assert.True(details.GetProperty("observed_bytes_lower_bound").GetInt64() > ResponsesRequestBodyBudget.CodexLimitBytes);
        Assert.Equal("request_body", details.GetProperty("failure_phase").GetString());
        Assert.False(details.GetProperty("retry_after_compaction").GetBoolean());
    }

    [Fact]
    public async Task Codex_client_can_send_a_zstd_image_body_over_20_mib_and_continue()
    {
        const int imageBytes = 32 * 1024 * 1024;
        var image = new byte[imageBytes];
        RandomNumberGenerator.Fill(image);
        var modelId = Assert.Single(_app.Services.GetRequiredService<GatewayCatalog>().GetEnabledModels()).PublicModelId;
        var firstBody = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = modelId,
            input = new[] { new { type = "message", role = "user", content = new object[] {
                new { type = "input_text", text = "Inspect this image" },
                new { type = "input_image", image_url = "data:image/png;base64," + Convert.ToBase64String(image) }
            } } }
        });
        var compressed = CompressZstd(firstBody);
        Assert.True(firstBody.Length > 30 * 1024 * 1024);
        Assert.True(compressed.Length > 20 * 1024 * 1024);
        Assert.True(compressed.Length > 30 * 1024 * 1024);

        using var firstRequest = CreateCodexRequest(compressed, zstd: true);
        using var firstResponse = await _client.SendAsync(firstRequest);
        var firstResponseBody = await firstResponse.Content.ReadAsStringAsync();
        Assert.True(firstResponse.IsSuccessStatusCode, firstResponseBody);
        using var firstResponseJson = JsonDocument.Parse(firstResponseBody);
        var responseId = firstResponseJson.RootElement.GetProperty("id").GetString();
        Assert.Equal("resp-mock-1", responseId);

        using var continuation = CreateCodexRequest(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            model = modelId,
            previous_response_id = responseId,
            input = "Continue with the image findings."
        })));
        using var continuationResponse = await _client.SendAsync(continuation);
        var continuationBody = await continuationResponse.Content.ReadAsStringAsync();

        // The bounded replay store deliberately cannot retain this image history.
        Assert.Equal(HttpStatusCode.Conflict, continuationResponse.StatusCode);
        Assert.Contains("previous_response_unavailable", continuationBody);
        Assert.Single(_executor.Requests);

        // A full-history client can continue without depending on the rejected snapshot.
        var fullHistory = System.Text.Json.Nodes.JsonNode.Parse(firstBody)!.AsObject();
        fullHistory["input"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse(
            "{\"type\":\"message\",\"role\":\"user\",\"content\":\"Continue with the image findings.\"}"));
        using var fullRequest = CreateCodexRequest(CompressZstd(Encoding.UTF8.GetBytes(fullHistory.ToJsonString())), zstd: true);
        using var fullResponse = await _client.SendAsync(fullRequest);
        Assert.True(fullResponse.IsSuccessStatusCode, await fullResponse.Content.ReadAsStringAsync());
        Assert.Equal(2, _executor.Requests.Count);
    }

    [Fact]
    public async Task A_token_with_a_different_account_header_is_still_unauthorized()
    {
        var response = await PostResponsesAsync(
            CodexClientTokenFactory.Create(),
            "11111111-2222-3333-4444-555555555555");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("invalid_local_api_key", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_local_api_key_header_is_missing_without_any_bearer()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent("{\"model\":\"missing\",\"input\":\"hi\"}", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("local_api_key_required", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_local_api_key_still_authenticates_the_responses_endpoint()
    {
        var response = await PostResponsesAsync(RawLocalApiKey, accountHeader: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("model_not_found", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, CodexConnectionMode.External)]
    [InlineData("external", CodexConnectionMode.External)]
    [InlineData("statistics", CodexConnectionMode.Statistics)]
    [InlineData("", CodexConnectionMode.Statistics)]
    [InlineData("broken", CodexConnectionMode.Statistics)]
    public void Codex_mode_preserves_legacy_defaults_and_fails_closed(string? value, CodexConnectionMode expected)
    {
        Assert.Equal(expected, CodexConnectionModeSettings.Parse(value));
        Assert.Equal(expected, CodexConnectionModeSettings.Parse(CodexConnectionModeSettings.Serialize(expected)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Statistics_sync_preserves_native_selector_rows_and_never_promotes_hidden_models(bool reviewAvailable)
    {
        const string bundled = """
            {"models":[{"slug":"gpt-registered","visibility":"list","priority":36,"context_window":900000,
                        "auto_compact_token_limit":720000,"default_reasoning_level":"high",
                        "supported_reasoning_levels":[{"effort":"high","description":"native"}],
                        "service_tiers":[{"id":"priority","name":"Native Fast"}],"multi_agent_version":"native",
                        "base_instructions":"native"},
                       {"slug":"gpt-hidden","visibility":"hide","supported_in_api":false},
                       {"slug":"codex-auto-review","visibility":"hide"},{"slug":"gpt-reserve","visibility":"hide"},
                       {"slug":"gpt-unavailable","visibility":"list"}],"native_top_level":true}
            """;
        const string gateway = """
            {"connection_mode":"statistics","native_auto_review_available":false,
             "models":[{"slug":"gpt-hidden","visibility":"list","supported_in_api":true},
                       {"slug":"gpt-registered","visibility":"list","priority":0,"context_window":32000,
                        "auto_compact_token_limit":28800,"default_reasoning_level":"low","service_tiers":[]},
                       {"slug":"gpt-reserve","visibility":"list"}]}
            """;
        using var native = JsonDocument.Parse(bundled);
        using var merged = JsonDocument.Parse(CodexModelCatalogMergeBuilder.Build(bundled,
            reviewAvailable ? gateway.Replace(":false", ":true", StringComparison.Ordinal) : gateway));
        var displayed = merged.RootElement.GetProperty("models").EnumerateArray().ToArray();
        var expected = native.RootElement.GetProperty("models").EnumerateArray().Take(reviewAvailable ? 3 : 2).ToArray();
        Assert.Equal(expected.Length, displayed.Length);
        for (var index = 0; index < expected.Length; index++)
            Assert.True(JsonElement.DeepEquals(expected[index], displayed[index]));
        Assert.True(merged.RootElement.GetProperty("native_top_level").GetBoolean());
        Assert.False(merged.RootElement.TryGetProperty("connection_mode", out _));
    }

    [Fact]
    public void Statistics_sync_can_append_an_oauth_alias_without_fabricating_native_metadata()
    {
        const string native = """
            {"models":[{"slug":"gpt-current","visibility":"list","base_instructions":"native","shell_type":"shell_command"}]}
            """;
        const string gateway = """
            {"connection_mode":"statistics","models":[{"slug":"llmgw_stats_account_alias","display_name":"New GPT","visibility":"list",
                                                       "supported_in_api":true,"context_window":1000000}]}
            """;
        using var merged = JsonDocument.Parse(CodexModelCatalogMergeBuilder.Build(native, gateway));
        var entry = Assert.Single(merged.RootElement.GetProperty("models").EnumerateArray());
        Assert.Equal("llmgw_stats_account_alias", entry.GetProperty("slug").GetString());
        Assert.Equal("list", entry.GetProperty("visibility").GetString());
    }

    [Fact]
    public void Statistics_alias_preserves_known_native_metadata_and_hidden_visibility()
    {
        const string native = """
            {"models":[{"slug":"gpt-native","visibility":"list","context_window":900000,"auto_compact_token_limit":800000,
                        "service_tiers":[{"id":"priority"}],"priority":2},
                       {"slug":"gpt-hidden","visibility":"hide","priority":3}]}
            """;
        const string gateway = """
            {"connection_mode":"statistics",
             "native_model_slugs":{"llmgw_stats_native":"gpt-native","llmgw_stats_hidden":"gpt-hidden"},
             "models":[{"slug":"llmgw_stats_native","display_name":"Account 2","visibility":"list","context_window":32000},
                       {"slug":"llmgw_stats_hidden","visibility":"list"}]}
            """;
        using var merged = JsonDocument.Parse(CodexModelCatalogMergeBuilder.Build(native, gateway));
        var rows = merged.RootElement.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal("llmgw_stats_native", rows[0].GetProperty("slug").GetString());
        Assert.Equal("Account 2", rows[0].GetProperty("display_name").GetString());
        Assert.Equal(900000, rows[0].GetProperty("context_window").GetInt32());
        Assert.Equal(800000, rows[0].GetProperty("auto_compact_token_limit").GetInt32());
        Assert.Equal("priority", rows[0].GetProperty("service_tiers")[0].GetProperty("id").GetString());
        Assert.Equal("hide", rows[1].GetProperty("visibility").GetString());
    }

    [Fact]
    public void Statistics_sync_refuses_a_catalog_without_a_selectable_native_model()
    {
        const string native = """{"models":[{"slug":"gpt-hidden","visibility":"hide"},{"slug":"gpt-native","visibility":"list"}]}""";
        const string gateway = """{"connection_mode":"statistics","models":[{"slug":"gpt-hidden","visibility":"list"},{"slug":"gpt-not-selectable","visibility":"hide"}]}""";
        Assert.Throws<ArgumentException>(() => CodexModelCatalogMergeBuilder.Build(native, gateway));
    }

    [Theory]
    [InlineData(256_000, 256_000, 230_400, 256_000, 100_000, 256_000, 230_400)]
    [InlineData(400_000, 400_000, 360_000, 400_000, 360_000, 400_000, 360_000)]
    [InlineData(1_024_000, 872_000, 784_800, 872_000, 784_800, 872_000, 784_800)]
    public void Statistics_sync_applies_unified_context_cap_to_native_alias_review_and_routed_rows(
        int cap,
        int expectedDefaultWindow,
        int expectedDefaultCompact,
        int expectedTightWindow,
        int expectedTightCompact,
        int expectedReviewWindow,
        int expectedReviewCompact)
    {
        const string bundled = """
            {"models":[
              {"slug":"gpt-native","visibility":"list","context_window":272000,"max_context_window":872000,"effective_context_window_percent":95},
              {"slug":"gpt-tight","visibility":"list","context_window":272000,"max_context_window":872000,"effective_context_window_percent":95,"auto_compact_token_limit":100000},
              {"slug":"codex-auto-review","visibility":"hide","context_window":272000,"max_context_window":872000,"effective_context_window_percent":95}
            ]}
            """;
        var routedWindow = Math.Min(1_024_000, cap);
        var routedCompact = (long)routedWindow * 9 / 10;
        var gateway = $$"""
            {"connection_mode":"statistics",
             "native_auto_review_available":true,
             "unified_context_window_cap":{{cap}},
             "native_model_slugs":{"llmgw_stats_native":"gpt-native"},
             "models":[
               {"slug":"gpt-native","visibility":"list","context_window":{{routedWindow}}},
               {"slug":"gpt-tight","visibility":"list","context_window":{{routedWindow}}},
               {"slug":"llmgw_stats_native","display_name":"Account 2","visibility":"list","context_window":{{routedWindow}}},
               {"slug":"gpt-new-routed","display_name":"New Routed","visibility":"list","context_window":{{routedWindow}},"max_context_window":{{routedWindow}},"effective_context_window_percent":95,"auto_compact_token_limit":{{routedCompact}}}
             ]}
            """;

        using var merged = JsonDocument.Parse(CodexModelCatalogMergeBuilder.Build(bundled, gateway));
        Assert.False(merged.RootElement.TryGetProperty(CodexInternalModels.UnifiedContextWindowCapProperty, out _));
        var rows = merged.RootElement.GetProperty("models").EnumerateArray()
            .ToDictionary(static row => row.GetProperty("slug").GetString()!, StringComparer.Ordinal);
        Assert.All(rows.Values, row =>
            Assert.False(row.TryGetProperty(CodexInternalModels.UnifiedContextWindowCapProperty, out _)));

        Assert.Equal(expectedDefaultWindow, rows["gpt-native"].GetProperty("context_window").GetInt32());
        Assert.Equal(expectedDefaultWindow, rows["gpt-native"].GetProperty("max_context_window").GetInt32());
        Assert.Equal(expectedDefaultCompact, rows["gpt-native"].GetProperty("auto_compact_token_limit").GetInt64());
        Assert.Equal(95, rows["gpt-native"].GetProperty("effective_context_window_percent").GetInt32());

        Assert.Equal(expectedTightWindow, rows["gpt-tight"].GetProperty("context_window").GetInt32());
        Assert.Equal(expectedTightWindow, rows["gpt-tight"].GetProperty("max_context_window").GetInt32());
        Assert.Equal(expectedTightCompact, rows["gpt-tight"].GetProperty("auto_compact_token_limit").GetInt64());

        Assert.Equal(expectedDefaultWindow, rows["llmgw_stats_native"].GetProperty("context_window").GetInt32());
        Assert.Equal(expectedDefaultCompact, rows["llmgw_stats_native"].GetProperty("auto_compact_token_limit").GetInt64());

        Assert.Equal(expectedReviewWindow, rows["codex-auto-review"].GetProperty("context_window").GetInt32());
        Assert.Equal(expectedReviewCompact, rows["codex-auto-review"].GetProperty("auto_compact_token_limit").GetInt64());

        Assert.Equal(routedWindow, rows["gpt-new-routed"].GetProperty("context_window").GetInt32());
        Assert.Equal(routedCompact, rows["gpt-new-routed"].GetProperty("auto_compact_token_limit").GetInt64());
    }

    [Fact]
    public async Task Statistics_catalog_endpoint_applies_unified_context_cap_only_when_enabled()
    {
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        await _configurationRepository.SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CodexConnectionModeSettings.SettingKey] = "statistics",
            [CodexContextWindowSettings.EnabledSettingKey] = "false",
            [CodexContextWindowSettings.TokenCountSettingKey] = "400000"
        });
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();

        using (var disabledRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/models/codex"))
        {
            disabledRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RawLocalApiKey);
            using var disabledResponse = await _client.SendAsync(disabledRequest);
            Assert.Equal(HttpStatusCode.OK, disabledResponse.StatusCode);
            using var disabledDoc = JsonDocument.Parse(await disabledResponse.Content.ReadAsStringAsync());
            Assert.False(disabledDoc.RootElement.TryGetProperty(CodexInternalModels.UnifiedContextWindowCapProperty, out _));
            Assert.All(disabledDoc.RootElement.GetProperty("models").EnumerateArray(), row =>
                Assert.True(row.GetProperty("context_window").GetInt32() > 400_000));
        }

        await _configurationRepository.SetAppSettingAsync(CodexContextWindowSettings.EnabledSettingKey, "true");
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();

        using (var enabledRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/models/codex"))
        {
            enabledRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RawLocalApiKey);
            using var enabledResponse = await _client.SendAsync(enabledRequest);
            Assert.Equal(HttpStatusCode.OK, enabledResponse.StatusCode);
            using var enabledDoc = JsonDocument.Parse(await enabledResponse.Content.ReadAsStringAsync());
            Assert.Equal(400_000, enabledDoc.RootElement.GetProperty(CodexInternalModels.UnifiedContextWindowCapProperty).GetInt32());
            Assert.All(enabledDoc.RootElement.GetProperty("models").EnumerateArray(), row =>
            {
                Assert.Equal(400_000, row.GetProperty("context_window").GetInt32());
                Assert.Equal(400_000, row.GetProperty("max_context_window").GetInt32());
                Assert.Equal(360_000, row.GetProperty("auto_compact_token_limit").GetInt32());
            });
        }
    }

    [Fact]
    public async Task Statistics_keeps_native_review_available_without_a_public_model_mapping()
    {
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();

        using var catalog = new HttpRequestMessage(HttpMethod.Get, "/v1/models/codex");
        catalog.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RawLocalApiKey);
        using var list = await _client.SendAsync(catalog);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var document = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.GetProperty("native_auto_review_available").GetBoolean());
        Assert.DoesNotContain(document.RootElement.GetProperty("models").EnumerateArray(),
            static row => row.GetProperty("slug").GetString() == CodexInternalModels.AutoReview);

        await AssertCodexStatusAsync(CodexInternalModels.AutoReview, HttpStatusCode.OK);
        Assert.Single(_executor.Requests);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task Auto_review_local_zero_is_limited_to_authenticated_native_calls(bool statistics, bool stream, bool authenticated)
    {
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        if (!statistics)
        {
            // The external route uses the provider-keyed primary account, unlike statistics.
            var native = (await _oauthRepository.FindAccountAsync(CodexClientTokenFactory.AccountId))!;
            var credential = (await _oauthRepository.GetCredentialAsync(native.Id))!;
            await _oauthRepository.SaveAsync(
                native with
                {
                    Id = "auth-provider",
                    MetadataJson = JsonSerializer.Serialize(new { chatgptAccountId = CodexClientTokenFactory.AccountId })
                },
                credential with { AccountId = "auth-provider" });
        }
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, statistics ? "statistics" : "external");
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();

        const string completed = """{"id":"resp-review","object":"response","status":"completed","service_tier":"default","output":[],"usage":{"input_tokens":17,"input_tokens_details":{"cached_tokens":6},"output_tokens":4,"total_tokens":21}}""";
        _executor.JsonResponse = completed;
        _executor.StreamingResponse = "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":" + completed + "}\n\n";
        _executor.RecordSyntheticSend = true;
        using var request = CreateCodexRequest(JsonSerializer.SerializeToUtf8Bytes(new { model = CodexInternalModels.AutoReview, stream, input = "fixture" }));
        if (!authenticated)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RawLocalApiKey);
            request.Headers.Remove("chatgpt-account-id");
        }
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadAsStringAsync();
        if (statistics) Assert.Equal(stream ? _executor.StreamingResponse : completed, payload);
        Assert.Single(_executor.Requests);

        var ledger = _app.Services.GetRequiredService<IUsageLedger>();
        UsageRecord? record = null;
        for (var i = 0; i < 50 && record is null; i++)
        {
            record = (await ledger.GetRecentAsync()).FirstOrDefault(x => x.PublicModelId == CodexInternalModels.AutoReview);
            if (record is null) await Task.Delay(40);
        }
        Assert.NotNull(record);
        var attempt = Assert.Single(record.Attempts);
        Assert.Equal(17, attempt.Tokens.InputTokens);
        Assert.Equal(6, attempt.Tokens.CachedReadTokens);
        Assert.Equal(4, attempt.Tokens.OutputTokens);
        Assert.Equal("test-oauth-scope", attempt.OAuthAccountScopeKey);
        Assert.Equal(authenticated ? 0m : (decimal?)null, attempt.EstimatedCost);
        Assert.Equal(authenticated, attempt.CostSource == "gateway-codex-auto-review-zero");
        Assert.Null(attempt.RequestedServiceTier);
        Assert.Equal("default", attempt.ReportedServiceTier);
    }

    [Fact]
    public async Task Statistics_isolated_from_public_mapping_race_and_disabled_model_switches_until_external_reload()
    {
        // These tests control reloads explicitly and seed an in-memory-only model catalog.
        // A delayed poll could otherwise replace it with the persisted fixture mid-assertion.
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        var runtime = _app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        var catalog = _app.Services.GetRequiredService<GatewayCatalog>();
        Assert.Equal(CodexConnectionMode.External, runtime.CodexConnectionMode);
        await _configurationRepository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        await runtime.ReloadAsync();
        Assert.Equal(CodexConnectionMode.Statistics, runtime.CodexConnectionMode);
        Assert.True(runtime.PortableContextEnabled);

        var oauth = new Provider("auth-provider", "Account", "", ProviderKind.CodexOAuth);
        var thirdParty = new Provider("third", "External", "http://127.0.0.1:1/v1");
        var disabled = new ProviderModel("disabled", oauth.Id, "gpt-disabled", isEnabled: false);
        var other = new ProviderModel("other", thirdParty.Id, "third-party");
        catalog.ReplaceAll([oauth, thirdParty],
            [disabled, other, new ProviderModel("review", oauth.Id, "codex-auto-review"),
                new ProviderModel("reserve", oauth.Id, "GPT-RESERVE"),
                new ProviderModel("similar", oauth.Id, "gpt-reserve-preview"),
                new ProviderModel("luna", oauth.Id, "gpt-6-luna")],
            [ExposedModel.Direct("gpt-disabled", "shadow", new DirectModelMapping(other.Id)),
                ExposedModel.Direct("external-only", "foreign", new DirectModelMapping(other.Id)),
                ExposedModel.Race("pool", "pool", new RaceModelConfig([new RaceModelMember(other.Id)]))]);

        string[] expected = ["gpt-6-luna", "gpt-disabled", "gpt-reserve-preview"];
        Assert.Equal(expected, await ReadModeIdsAsync("/v1/models/codex", local: true));
        Assert.Equal(expected, await ReadModeIdsAsync("/v1/models/codex"));
        Assert.Equal(expected, await ReadModeIdsAsync("/v1/models"));
        Assert.Contains("external-only", await ReadModeIdsAsync("/v1/models", local: true));
        Assert.False(catalog.FindById(disabled.Id)!.IsEnabled);
        Assert.Equal(other.Id, catalog.FindEnabledByPublicModelId("gpt-disabled")!.DirectMapping!.ProviderModelId);

        foreach (var id in new[] { "pool", "external-only", "gpt-reserve", "External/third-party", "disabled" })
            await AssertCodexStatusAsync(id, HttpStatusCode.NotFound);
        await AssertCodexStatusAsync("external-only", HttpStatusCode.Forbidden, "/v1/chat/completions");
        Assert.Empty(_executor.Requests);
        await AssertCodexStatusAsync("gpt-disabled", HttpStatusCode.OK);
        using var sent = JsonDocument.Parse(Assert.Single(_executor.Requests));
        Assert.Equal("gpt-disabled", sent.RootElement.GetProperty("model").GetString());
        Assert.False(catalog.FindById(disabled.Id)!.IsEnabled);

        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "external");
        await runtime.ReloadAsync();
        Assert.Equal(CodexConnectionMode.External, runtime.CodexConnectionMode);
        Assert.True(runtime.PortableContextEnabled);
        Assert.DoesNotContain("gpt-disabled", await ReadModeIdsAsync("/v1/models/codex"));
        await AssertCodexStatusAsync("gpt-disabled", HttpStatusCode.NotFound);
        Assert.Single(_executor.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Statistics_preserves_native_continuation_tools_and_stream_without_gateway_replay(bool hasTerminal)
    {
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        var runtime = _app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await _configurationRepository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        await _configurationRepository.UpsertExposedModelAsync(new StoredExposedModel(
            "public-native", "gpt-test", "GPT test", "direct", "auth-model", null, true, 0));
        await runtime.ReloadAsync();

        // There is no entry for this upstream ID in the gateway's replay store.
        // A duplicate tool-call ID and an opaque checkpoint also belong to Codex,
        // not to the gateway's portability or normalization code.
        var raw = """
            { "model":"gpt-test", "previous_response_id":"resp_native_not_in_gateway", "stream":true,
              "temperature":0.7, "input":[{"type":"function_call","call_id":"c1","name":"fixture","arguments":"{}"},
              {"type":"function_call_output","call_id":"c1","output":"fixture"},
              {"type":"compaction","encrypted_content":"native-opaque"}] }
            """;
        const string delta = "event: response.output_text.delta\r\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"原生\"}\r\n\r\n";
        const string end = "event: response.completed\r\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_stats_native\",\"status\":\"completed\",\"usage\":{\"input_tokens\":17,\"input_tokens_details\":{\"cached_tokens\":6},\"output_tokens\":4,\"total_tokens\":21}}}\r\n\r\n";
        var upstream = delta + (hasTerminal ? end : string.Empty);
        _executor.StreamingResponse = upstream;
        using var request = CreateCodexRequest(Encoding.UTF8.GetBytes(raw));
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Encoding.UTF8.GetBytes(upstream), await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(raw, Assert.Single(_executor.Requests));

        var ledger = _app.Services.GetRequiredService<IUsageLedger>();
        UsageRecord? record = null;
        for (var i = 0; i < 50 && record is null; i++)
        {
            record = (await ledger.GetRecentAsync()).FirstOrDefault(x => x.PublicModelId == "gpt-test");
            if (record is null) await Task.Delay(40);
        }
        Assert.NotNull(record);
        if (hasTerminal)
        {
            var tokens = Assert.Single(record.Attempts).Tokens;
            Assert.Equal(17, tokens.InputTokens);
            Assert.Equal(6, tokens.CachedReadTokens);
            Assert.Equal(4, tokens.OutputTokens);

            // Switching to external mode must not reveal a replay snapshot from
            // the statistics turn that just completed.
            await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "external");
            await runtime.ReloadAsync();
            const string follow = """{"model":"gpt-test","previous_response_id":"resp_stats_native","input":"next"}""";
            using var externalRequest = CreateCodexRequest(Encoding.UTF8.GetBytes(follow));
            using var externalResponse = await _client.SendAsync(externalRequest);
            Assert.False(externalResponse.IsSuccessStatusCode);
            Assert.Contains("previous_response_unavailable", await externalResponse.Content.ReadAsStringAsync());
            Assert.Single(_executor.Requests);
        }
    }

    [Fact]
    public async Task Statistics_exposes_and_routes_account_gpt_without_local_models_but_external_does_not()
    {
        await _configurationRepository.DeleteProviderModelAsync("auth-model");
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        _discovery.Slugs = ["gpt-new-native", "gpt-reserve", "codex-auto-review", "other-provider/model", "gpt-5.6-terra"];
        var runtime = _app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.ReloadAsync();
        Assert.True(await CodexStatisticsCatalog.HasUsableAccountAsync(_configurationRepository, _oauthRepository));
        Assert.Equal(new[] { "gpt-new-native" }, await ReadModeIdsAsync("/v1/models/codex", local: true));
        Assert.Equal(new[] { "gpt-new-native" }, await ReadModeIdsAsync("/v1/models/codex"));
        Assert.All(_discovery.Accounts, account => Assert.Equal(CodexClientTokenFactory.AccountId, account));

        const string body = """{"model":"gpt-new-native","input":"hello","reasoning":{"effort":"high"}}""";
        using var own = CreateCodexRequest(Encoding.UTF8.GetBytes(body));
        using var response = await _client.SendAsync(own);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(body, Assert.Single(_executor.Requests));
        var stored = await _configurationRepository.LoadRuntimeSnapshotAsync([]);
        Assert.Empty(stored.ProviderModels);

        var discoveryCalls = _discovery.Accounts.Count;
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "external");
        await runtime.ReloadAsync();
        Assert.DoesNotContain("gpt-new-native", await ReadModeIdsAsync("/v1/models/codex", local: true));
        using var external = CreateCodexRequest(Encoding.UTF8.GetBytes(body));
        using var externalResponse = await _client.SendAsync(external);
        Assert.False(externalResponse.IsSuccessStatusCode);
        Assert.Equal(discoveryCalls, _discovery.Accounts.Count);
        Assert.Single(_executor.Requests);
    }

    [Fact]
    public async Task Statistics_discovered_model_is_not_routed_using_a_different_oauth_account()
    {
        const string foreign = "foreign-provider";
        await _configurationRepository.DeleteProviderModelAsync("auth-model");
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        await _configurationRepository.UpsertProviderAsync(
            new StoredProvider(foreign, foreign, "", "", true, 0, Kind: ProviderKind.CodexOAuth));
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        var other = new OAuthAccount(foreign, foreign, OAuthProviderKind.Codex, foreign, null, null,
            true, OAuthAccountState.Ready, expiry, null, null, null, null, null, "{}");
        await _oauthRepository.SaveAsync(other, new OAuthCredential(foreign,
            new OAuthSecretProtector().Protect("synthetic-foreign"), null, null, "Bearer", expiry, null, 1));
        _discovery.PerAccount[foreign] = ["gpt-foreign"];
        _discovery.PerAccount[CodexClientTokenFactory.AccountId] = ["gpt-own"];
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        Assert.Equal(new[] { "gpt-foreign", "gpt-own" }, await ReadModeIdsAsync("/v1/models/codex", local: true));
        _discovery.Accounts.Clear();
        Assert.Equal(new[] { "gpt-own" }, await ReadModeIdsAsync("/v1/models/codex"));
        await AssertCodexStatusAsync("gpt-foreign", HttpStatusCode.NotFound);
        Assert.All(_discovery.Accounts, account => Assert.Equal(CodexClientTokenFactory.AccountId, account));
        Assert.Empty(_executor.Requests);
    }

    [Fact]
    public async Task Statistics_preflight_matches_catalog_without_writing_mode_or_needing_server()
    {
        var stored = new SqliteGatewayConfigurationRepository(_directories);
        var accounts = new SqliteOAuthCredentialRepository(_directories);
        await _app.StopAsync();
        Assert.True(await CodexStatisticsCatalog.HasUsableModelsAsync(stored, accounts));
        await stored.DeleteProviderModelAsync("auth-model");
        Assert.False(await CodexStatisticsCatalog.HasUsableModelsAsync(stored, accounts));
        foreach (var hidden in new[] { "gpt-reserve", "codex-auto-review" })
            await stored.UpsertProviderModelAsync(new StoredProviderModel(hidden, "auth-provider", hidden, hidden, "{}", true, 0));
        await stored.UpsertProviderModelAsync(new StoredProviderModel(
            "audio", "auth-provider", "audio", "Audio", "{}", true, 1, ModelTypesJson: """["SpeechSynthesis"]"""));
        Assert.False(await CodexStatisticsCatalog.HasUsableModelsAsync(stored, accounts));
        await stored.UpsertProviderModelAsync(new StoredProviderModel(
            "off", "auth-provider", "gpt-off", "Disabled model", "{}", false, 2));
        Assert.True(await CodexStatisticsCatalog.HasUsableModelsAsync(stored, accounts));
        await accounts.DeleteAsync(CodexClientTokenFactory.AccountId);
        Assert.False(await CodexStatisticsCatalog.HasUsableModelsAsync(stored, accounts));
        Assert.Null(await stored.GetAppSettingAsync(CodexConnectionModeSettings.SettingKey));
    }

    [Fact]
    public async Task Statistics_subagent_choices_match_local_sync_even_when_an_earlier_provider_is_unavailable()
    {
        var repository = _configurationRepository;
        await repository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "statistics");
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "auth-model", "auth-provider", "gpt-test", "GPT test", "{}", false, 0));
        foreach (var provider in new[] { "a-disabled", "a-no-account" })
        {
            await repository.UpsertProviderAsync(new StoredProvider(
                provider, provider, "", "", provider != "a-disabled", 0, Kind: ProviderKind.CodexOAuth));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                provider + "-model", provider, provider == "a-disabled" ? "gpt-test" : "gpt-absent",
                "Unavailable", "{}", true, 0));
        }
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "review", "auth-provider", "codex-auto-review", "Hidden", "{}", true, 1));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "other", "auth-provider", "gpt-other", "Custom label", "{}", true, 2));
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();

        var stored = await repository.LoadRuntimeSnapshotAsync([CodexConnectionModeSettings.SettingKey]);
        var choices = await CodexStatisticsCatalog.GetUsableModelsAsync(stored, _oauthRepository);
        Assert.Equal(await ReadModeIdsAsync("/v1/models/codex", local: true),
            choices.Select(m => m.Slug).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(2, choices.Count);
        var duplicate = Assert.Single(choices, m => m.ProviderModelId == "auth-model");
        Assert.Equal("auth-provider", duplicate.ProviderId);
        Assert.StartsWith("llmgw_stats_", duplicate.Slug);
        Assert.Contains("Auth test", duplicate.DisplayName, StringComparison.Ordinal);
        Assert.Contains("GPT test", duplicate.DisplayName, StringComparison.Ordinal);
        Assert.Equal("Custom label", Assert.Single(choices, m => m.Slug == "gpt-other").DisplayName);
        await _oauthRepository.DeleteAsync(CodexClientTokenFactory.AccountId);
        Assert.Empty(await CodexStatisticsCatalog.GetUsableModelsAsync(stored, _oauthRepository));
    }

    [Fact]
    public async Task Statistics_duplicate_ids_are_stable_and_never_bill_a_different_account()
    {
        // These tests control reloads explicitly and seed an in-memory-only model catalog.
        // A delayed poll could otherwise replace it with the persisted fixture mid-assertion.
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        var runtime = _app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        var catalog = _app.Services.GetRequiredService<GatewayCatalog>();
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var protector = new OAuthSecretProtector();
        foreach (var id in new[] { "b", "c", "d", "e" })
        {
            await _configurationRepository.UpsertProviderAsync(
                new StoredProvider(id, id, "", "", id != "c", 0, Kind: ProviderKind.CodexOAuth));
            var account = new OAuthAccount(id, id, OAuthProviderKind.Codex, id, null, null,
                id != "d", OAuthAccountState.Ready, expires, null, null, null, null, null, "{}");
            await _oauthRepository.SaveAsync(account, new OAuthCredential(id, protector.Protect("synthetic-" + id),
                null, null, "Bearer", expires, null, 1));
        }
        await _configurationRepository.SetAppSettingAsync(CodexConnectionModeSettings.SettingKey, "invalid");
        await runtime.ReloadAsync();
        var providers = new[] { "auth-provider", "b", "c", "d", "e", "missing" }
            .Select(id => new Provider(id, "Name", "", ProviderKind.CodexOAuth, isEnabled: id != "c")).ToArray();
        ProviderModel[] models =
        [
            new("a", "auth-provider", "gpt-test"),
            new("duplicate", "auth-provider", "gpt-test", isEnabled: false),
            new("foreign", "b", "gpt-test"),
            new("off", "c", "gpt-off"),
            new("disabled", "d", "gpt-disabled-account"),
            new("other", "e", "gpt-other"),
            new("missing", "missing", "gpt-no-account")
        ];
        catalog.ReplaceAll(providers, models, []);
        var all = await ReadModeIdsAsync("/v1/models/codex", local: true);
        Assert.Equal(4, all.Distinct().Count());
        var own = await ReadModeIdsAsync("/v1/models/codex");
        Assert.Equal(2, own.Length);
        Assert.Contains("gpt-test", own);
        var ownAlias = Assert.Single(own, slug => slug != "gpt-test");
        Assert.StartsWith("llmgw_stats_", ownAlias);
        catalog.ReplaceAll(providers.Reverse(), models.Reverse(), []);
        Assert.Equal(all, await ReadModeIdsAsync("/v1/models/codex", local: true));
        foreach (var id in all.Except(own))
            await AssertCodexStatusAsync(id, HttpStatusCode.NotFound);
        await AssertCodexStatusAsync(ownAlias, HttpStatusCode.OK);
        using var sent = JsonDocument.Parse(Assert.Single(_executor.Requests));
        Assert.Equal("gpt-test", sent.RootElement.GetProperty("model").GetString());

        catalog.ReplaceAll(providers, models.Where(m => m.ProviderId != "auth-provider"), []);
        Assert.Empty(await ReadModeIdsAsync("/v1/models/codex"));
        await AssertCodexStatusAsync(ownAlias, HttpStatusCode.NotFound);
        await AssertCodexStatusAsync("gpt-test", HttpStatusCode.NotFound);
        Assert.Single(_executor.Requests);
    }

    private async Task<string[]> ReadModeIdsAsync(string path, bool local = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", local ? RawLocalApiKey : _trustedToken);
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);
        request.Headers.Add("originator", "codex_cli_rs");
        using var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var codex = path.EndsWith("/codex", StringComparison.Ordinal);
        return doc.RootElement.GetProperty(codex ? "models" : "data").EnumerateArray()
            .Select(item => item.GetProperty(codex ? "slug" : "id").GetString()!).Order(StringComparer.Ordinal).ToArray();
    }

    private async Task AssertCodexStatusAsync(string slug, HttpStatusCode expected, string path = "/v1/responses")
    {
        using var request = CreateCodexRequest(JsonSerializer.SerializeToUtf8Bytes(new { model = slug, input = "hello" }));
        request.RequestUri = new Uri(_client.BaseAddress!, path);
        using var response = await _client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    private async Task<HttpResponseMessage> PostResponsesAsync(string bearer, string? accountHeader)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent("{\"model\":\"missing\",\"input\":\"hi\"}", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (accountHeader is not null) request.Headers.Add("chatgpt-account-id", accountHeader);
        return await _client.SendAsync(request);
    }

    private HttpRequestMessage CreateCodexRequest(byte[] body, bool zstd = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (zstd) request.Content.Headers.ContentEncoding.Add("zstd");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _trustedToken);
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);
        return request;
    }

    private static byte[] CompressZstd(byte[] bytes)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(bytes).ToArray();
    }

    private sealed class ChunkedZeroContent(int chunkSize, long byteCount) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var buffer = new byte[chunkSize];
            for (var remaining = byteCount; remaining > 0; remaining -= chunkSize)
                await stream.WriteAsync(buffer.AsMemory(0, (int)Math.Min(remaining, chunkSize)));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ExecutorOverrideServiceProvider(IServiceProvider inner, ICodexResponsesExecutor executor,
        ICodexStatisticsModelDiscovery discovery) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ICodexResponsesExecutor) ? executor
            : serviceType == typeof(ICodexStatisticsModelDiscovery) ? discovery : inner.GetService(serviceType);
    }

    private sealed class StatisticsDiscovery : ICodexStatisticsModelDiscovery
    {
        public string[] Slugs { get; set; } = [];
        public Dictionary<string, string[]> PerAccount { get; } = new(StringComparer.Ordinal);
        public List<string> Accounts { get; } = [];

        public Task<IReadOnlyList<DiscoveredOAuthModel>> ReadAsync(
            OAuthAccount account, string? version, CancellationToken cancellationToken)
        {
            lock (Accounts) Accounts.Add(account.Id);
            IReadOnlyList<DiscoveredOAuthModel> models = PerAccount.GetValueOrDefault(account.Id, Slugs).Select(slug =>
                new DiscoveredOAuthModel(slug, slug, CapabilityProfile.FromSupported(Capability.TextGeneration),
                    [ReasoningEffort.High], "{}")).ToArray();
            return Task.FromResult(models);
        }
    }

    private sealed class RecordingCodexExecutor : ICodexResponsesExecutor
    {
        public List<string> Requests { get; } = [];
        public string? StreamingResponse { get; set; }

        public string? JsonResponse { get; set; }
        public bool RecordSyntheticSend { get; set; }

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            IReadOnlyDictionary<string, string>? forwardedHeaders, CancellationToken cancellationToken)
        {
            if (RecordSyntheticSend && executionCapture is not null)
            {
                executionCapture.OAuthAccountScopeKey = "test-oauth-scope";
                executionCapture.UpstreamRequestSent = true;
            }
            return ExecuteAsync(provider, accountId, CodexFastModeRequest.Apply(rawJson, useFastMode), streaming, cancellationToken);
        }

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
        {
            Requests.Add(rawJson);
            if (streaming && StreamingResponse is { } sse)
                return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                }));

            var id = "resp-mock-" + Requests.Count;
            var response = $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}]}""";
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonResponse ?? response, Encoding.UTF8, "application/json")
            }));
        }
    }

    [Fact]
    public async Task A_forged_signature_with_matching_account_claims_is_unauthorized()
    {
        var forged = _trustedToken[..(_trustedToken.LastIndexOf('.') + 1)] + "forged";
        using var response = await PostResponsesAsync(forged, CodexClientTokenFactory.AccountId);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Rotated_direct_codex_credential_rejects_old_bearer_and_accepts_current_bearer()
    {
        const string rotatedSubject = "rotated-codex-subject";
        var accountId = CodexClientTokenFactory.AccountId;
        var account = (await _oauthRepository.FindAccountAsync(accountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(accountId))!;
        var rotatedToken = CodexClientTokenFactory.Create(accountId, subject: rotatedSubject);
        var protector = new OAuthSecretProtector();

        await _oauthRepository.SaveAsync(
            account with { SubjectId = rotatedSubject },
            credential with
            {
                ProtectedAccessToken = protector.Protect(rotatedToken),
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
                Revision = 1
            });

        using var oldTokenResponse = await PostResponsesAsync(_trustedToken, accountId);
        Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResponse.StatusCode);

        using var currentTokenResponse = await PostResponsesAsync(rotatedToken, accountId);
        Assert.Equal(HttpStatusCode.NotFound, currentTokenResponse.StatusCode);
    }

    [Fact]
    public async Task An_unknown_account_cannot_self_authorize()
    {
        using var response = await PostResponsesAsync(CodexClientTokenFactory.Create(accountId: "unknown-review-account"), "unknown-review-account");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_disabled_saved_account_cannot_authenticate()
    {
        var account = (await _oauthRepository.FindAccountAsync(CodexClientTokenFactory.AccountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(account.Id))!;
        await _oauthRepository.SaveAsync(account with { Enabled = false }, credential);
        using var response = await PostResponsesAsync(_trustedToken, account.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Trusted_codex_credentials_remain_opt_in_and_are_not_anthropic_api_keys()
    {
        var authenticator = _app.Services.GetRequiredService<GatewayAuthenticator>();
        var request = CodexClientTokenFactory.CreateRequest(_trustedToken, CodexClientTokenFactory.AccountId);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.True((await authenticator.AuthenticateAsync(request)).IsAuthenticated);
        Assert.NotNull(LLMGateway.Server.OAuth.CodexClientToken.GetAuthenticated(request.HttpContext));
        var codexPartition = GatewayAuthenticationPartitionAccessor.Get(request.HttpContext);
        var authenticatedToken = LLMGateway.Server.OAuth.CodexClientToken.GetAuthenticated(request.HttpContext)!;
        Assert.Equal(
            GatewayAuthenticationPartition.ForCodexClientToken(CodexClientTokenFactory.AccountId, authenticatedToken.SubjectId),
            codexPartition);
        Assert.False((await authenticator.AuthenticateAnthropicMessagesAsync(request)).IsAuthenticated);
        Assert.Null(LLMGateway.Server.OAuth.CodexClientToken.GetAuthenticated(request.HttpContext));
        Assert.Null(GatewayAuthenticationPartitionAccessor.Get(request.HttpContext));
        var localRequest = CodexClientTokenFactory.CreateRequest(RawLocalApiKey, null);
        Assert.True((await authenticator.AuthenticateAsync(localRequest)).IsAuthenticated);
        Assert.Equal(GatewayAuthenticationPartition.ForLocalApiKey("auth-test-key"), GatewayAuthenticationPartitionAccessor.Get(localRequest.HttpContext));
        Assert.NotEqual(codexPartition, GatewayAuthenticationPartitionAccessor.Get(localRequest.HttpContext));
        await new SqliteGatewayConfigurationRepository(_directories).SetAppSettingAsync("Codex.AcceptClientToken", "false");
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        Assert.False((await authenticator.AuthenticateAsync(request)).IsAuthenticated);
    }

    [Fact]
    public async Task Concurrent_local_key_authentication_does_not_wait_for_or_duplicate_usage_writes()
    {
        await using var connection = new SqliteConnection($"Data Source={_directories.GetFilePath("gateway.db")}");
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE local_api_key_usage_write_probe (Id INTEGER PRIMARY KEY, Writes INTEGER NOT NULL);
                INSERT INTO local_api_key_usage_write_probe (Id, Writes) VALUES (1, 0);
                CREATE TRIGGER local_api_key_usage_write_probe_trigger
                AFTER UPDATE OF LastUsedAtUtc ON local_api_keys
                WHEN OLD.Id = 'auth-test-key'
                BEGIN
                    UPDATE local_api_key_usage_write_probe SET Writes = Writes + 1 WHERE Id = 1;
                END;
                BEGIN IMMEDIATE;
                """;
            await setup.ExecuteNonQueryAsync();
        }

        var authenticator = _app.Services.GetRequiredService<GatewayAuthenticator>();
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 128).Select(async _ =>
        {
            await start.Task.ConfigureAwait(false);
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = "Bearer " + RawLocalApiKey;
            var result = await authenticator.AuthenticateAsync(context.Request).ConfigureAwait(false);
            return (Result: result, Partition: GatewayAuthenticationPartitionAccessor.Get(context));
        }).ToArray();
        start.SetResult(true);

        var allRequests = Task.WhenAll(requests);
        var completedBeforeUnlock = await Task.WhenAny(allRequests, Task.Delay(TimeSpan.FromSeconds(5))) == allRequests;

        await using (var unlock = connection.CreateCommand())
        {
            unlock.CommandText = "ROLLBACK;";
            await unlock.ExecuteNonQueryAsync();
        }

        var results = await allRequests;
        Assert.True(completedBeforeUnlock, "Authentication waited for the SQLite telemetry write to finish.");
        Assert.All(results, result => Assert.Equal(GatewayAuthenticationStatus.Authenticated, result.Result.Status));
        Assert.All(results, result => Assert.Equal(
            GatewayAuthenticationPartition.ForLocalApiKey("auth-test-key"), result.Partition));

        async Task<long> ReadWriteCountAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Writes FROM local_api_key_usage_write_probe WHERE Id = 1;";
            return (long)(await command.ExecuteScalarAsync())!;
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        long writes = 0;
        while (DateTime.UtcNow < deadline)
        {
            writes = await ReadWriteCountAsync();
            if (writes > 0)
            {
                break;
            }

            await Task.Delay(20);
        }

        await Task.Delay(100);
        Assert.Equal(1, writes);
        Assert.Equal(1, await ReadWriteCountAsync());
    }

    [Fact]
    public async Task Missing_database_key_releases_its_usage_throttle_state()
    {
        // Preserve the deliberate divergence of SQLite data and the runtime key snapshot.
        await _app.Services.GetRequiredService<GatewayReloadWatcher>().StopAsync(CancellationToken.None);
        await _configurationRepository.DeleteLocalApiKeyAsync("auth-test-key");

        var authenticator = _app.Services.GetRequiredService<GatewayAuthenticator>();
        var request = CodexClientTokenFactory.CreateRequest(RawLocalApiKey, null);
        Assert.True((await authenticator.AuthenticateLocalApiKeyAsync(request)).IsAuthenticated);

        var writer = _app.Services.GetRequiredService<LocalApiKeyUsageTelemetryService>();
        var writeCompleted = new TaskCompletionSource<LocalApiKeyUsageWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(writer.TryQueue("usage-write-barrier", DateTime.UtcNow, writeCompleted.SetResult));
        Assert.Equal(
            LocalApiKeyUsageWriteResult.KeyMissing,
            await writeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        await _configurationRepository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "auth-test-key",
            "Authentication tests",
            LocalApiKey.ComputeSecretHash(RawLocalApiKey),
            true,
            DateTime.UtcNow,
            null));

        var secondRequest = CodexClientTokenFactory.CreateRequest(RawLocalApiKey, null);
        Assert.True((await authenticator.AuthenticateLocalApiKeyAsync(secondRequest)).IsAuthenticated);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        DateTime? lastUsedAt = null;
        while (DateTime.UtcNow < deadline)
        {
            lastUsedAt = (await _configurationRepository.LoadAsync()).LocalApiKeys
                .Single(key => key.Id == "auth-test-key").LastUsedAtUtc;
            if (lastUsedAt is not null)
            {
                break;
            }

            await Task.Delay(20);
        }

        Assert.NotNull(lastUsedAt);
    }

    [Fact]
    public async Task Failed_usage_write_does_not_affect_authentication_and_releases_throttle_state()
    {
        await using var connection = new SqliteConnection($"Data Source={_directories.GetFilePath("gateway.db")}");
        await connection.OpenAsync();
        await using (var createTrigger = connection.CreateCommand())
        {
            createTrigger.CommandText = """
                CREATE TRIGGER reject_local_api_key_usage_update
                BEFORE UPDATE OF LastUsedAtUtc ON local_api_keys
                WHEN OLD.Id = 'auth-test-key'
                BEGIN
                    SELECT RAISE(ABORT, 'test telemetry failure');
                END;
                """;
            await createTrigger.ExecuteNonQueryAsync();
        }

        var authenticator = _app.Services.GetRequiredService<GatewayAuthenticator>();
        var firstRequest = CodexClientTokenFactory.CreateRequest(RawLocalApiKey, null);
        Assert.True((await authenticator.AuthenticateLocalApiKeyAsync(firstRequest)).IsAuthenticated);

        var writer = _app.Services.GetRequiredService<LocalApiKeyUsageTelemetryService>();
        var writeCompleted = new TaskCompletionSource<LocalApiKeyUsageWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(writer.TryQueue("usage-write-barrier", DateTime.UtcNow, writeCompleted.SetResult));
        Assert.Equal(
            LocalApiKeyUsageWriteResult.KeyMissing,
            await writeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null((await _configurationRepository.LoadAsync()).LocalApiKeys.Single().LastUsedAtUtc);

        await using (var dropTrigger = connection.CreateCommand())
        {
            dropTrigger.CommandText = "DROP TRIGGER reject_local_api_key_usage_update;";
            await dropTrigger.ExecuteNonQueryAsync();
        }

        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        var secondRequest = CodexClientTokenFactory.CreateRequest(RawLocalApiKey, null);
        Assert.True((await authenticator.AuthenticateLocalApiKeyAsync(secondRequest)).IsAuthenticated);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        DateTime? lastUsedAt = null;
        while (DateTime.UtcNow < deadline)
        {
            lastUsedAt = (await _configurationRepository.LoadAsync()).LocalApiKeys.Single().LastUsedAtUtc;
            if (lastUsedAt is not null)
            {
                break;
            }

            await Task.Delay(20);
        }

        Assert.NotNull(lastUsedAt);
    }

    [Fact]
    public async Task Provider_keyed_codex_credential_requires_exact_account_subject_and_bearer()
    {
        const string effectiveAccountId = "provider-keyed-chatgpt-account";
        const string providerId = "auth-provider";
        const string subjectId = "provider-keyed-subject";
        var token = CodexClientTokenFactory.Create(effectiveAccountId, subjectId);
        var protector = new OAuthSecretProtector();
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        var account = new OAuthAccount(
            providerId,
            providerId,
            OAuthProviderKind.Codex,
            "Provider keyed account",
            "provider-keyed@example.test",
            subjectId,
            true,
            OAuthAccountState.Ready,
            expiresAt,
            null,
            null,
            null,
            null,
            null,
            $$"""{"chatgptAccountId":"{{effectiveAccountId}}"}""");
        var credential = new OAuthCredential(
            providerId,
            protector.Protect(token),
            null,
            null,
            "Bearer",
            expiresAt,
            null,
            1);
        await _oauthRepository.SaveAsync(account, credential);
        var validator = new CodexClientTokenValidator(_oauthRepository, protector, () => null);
        var request = CodexClientTokenFactory.CreateRequest(token, effectiveAccountId);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;

        Assert.NotNull(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(
            account with { MetadataJson = """{"chatgptAccountId":"different-account"}""" },
            credential);
        Assert.Null(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(
            account with { SubjectId = "different-subject" },
            credential);
        Assert.Null(await validator.ValidateAsync(request));

        var missingSubjectToken = CodexClientTokenFactory.Create(effectiveAccountId, subject: null);
        await _oauthRepository.SaveAsync(
            account,
            credential with { ProtectedAccessToken = protector.Protect(missingSubjectToken) });
        request.Headers.Authorization = "Bearer " + missingSubjectToken;
        Assert.Null(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(account, credential);
        var differentBearer = token[..(token.LastIndexOf('.') + 1)] + "different-signature";
        request.Headers.Authorization = "Bearer " + differentBearer;
        Assert.Null(await validator.ValidateAsync(request));
    }

    [Fact]
    public async Task Legacy_codex_credential_uses_the_same_identity_as_exact_route_resolution()
    {
        var account = (await _oauthRepository.FindAccountAsync(CodexClientTokenFactory.AccountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(account.Id))!;
        var validator = new CodexClientTokenValidator(_oauthRepository, new OAuthSecretProtector(), () => null);
        var request = CodexClientTokenFactory.CreateRequest(_trustedToken, account.Id);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;

        var claims = Assert.IsType<CodexClientToken>(await validator.ValidateAsync(request));
        await _oauthRepository.SaveAsync(account with { SubjectId = claims.SubjectId }, credential);
        Assert.NotNull(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(account with { SubjectId = "different-subject" }, credential);
        Assert.Null(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(account with { MetadataJson = """{"chatgptAccountId":"different-account"}""" }, credential);
        Assert.Null(await validator.ValidateAsync(request));
    }

    [Fact]
    public void Codex_client_authentication_partitions_distinguish_subjects_and_are_stable()
    {
        var first = GatewayAuthenticationPartition.ForCodexClientToken("account", "subject-a");
        var same = GatewayAuthenticationPartition.ForCodexClientToken("account", "subject-a");
        var other = GatewayAuthenticationPartition.ForCodexClientToken("account", "subject-b");
        var legacy = GatewayAuthenticationPartition.ForCodexClientToken("account");

        Assert.Equal(first, same);
        Assert.NotEqual(first, other);
        Assert.NotEqual(first, legacy);
    }

    [Fact]
    public async Task An_expired_saved_credential_cannot_authenticate()
    {
        var account = (await _oauthRepository.FindAccountAsync(CodexClientTokenFactory.AccountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(account.Id))!;
        await _oauthRepository.SaveAsync(account, credential with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) });
        using var response = await PostResponsesAsync(_trustedToken, account.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Local_profile_tokens_are_bound_to_file_contents_and_rotation()
    {
        const string accountId = "profile-only-review";
        var authPath = Path.Combine(_tempDir, "auth.json");
        var first = CodexClientTokenFactory.Create(accountId, subject: "first");
        var second = CodexClientTokenFactory.Create(accountId, subject: "second");
        async Task WriteProfile(string token) => await File.WriteAllTextAsync(authPath,
            JsonSerializer.Serialize(new { tokens = new { access_token = token, account_id = accountId } }));
        var validator = new LLMGateway.Server.OAuth.CodexClientTokenValidator(_oauthRepository, new OAuthSecretProtector(), () => authPath);
        var request = CodexClientTokenFactory.CreateRequest(first, accountId);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        await WriteProfile(first);
        Assert.NotNull(await validator.ValidateAsync(request));
        await WriteProfile(second);
        Assert.Null(await validator.ValidateAsync(request));
        request.Headers.Authorization = "Bearer " + second;
        Assert.NotNull(await validator.ValidateAsync(request));
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        Assert.Null(await validator.ValidateAsync(request));
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        await File.WriteAllTextAsync(authPath, "{malformed");
        Assert.Null(await validator.ValidateAsync(request));
        File.Delete(authPath);
        Assert.Null(await validator.ValidateAsync(request));
    }
}

