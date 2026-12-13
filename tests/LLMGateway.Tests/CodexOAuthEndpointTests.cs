using System.Net;
using System.Net.Http.Headers;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LLMGateway.Tests;

/// <summary>Local OAuth management endpoint smoke tests; no real OAuth endpoint or browser is contacted.</summary>
public sealed class CodexOAuthEndpointTests : IAsyncLifetime
{
    private const string ApiKey = "sk-local-oauth-endpoint-test";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-oauth-endpoint-tests-" + Guid.NewGuid().ToString("N"));
    private LocalAppDataDirectoryProvider _directories = null!;
    private SqliteGatewayConfigurationRepository _repository = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _directories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        _repository = new SqliteGatewayConfigurationRepository(_directories);
        await _repository.InitializeAsync();
        await _repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "test-key",
            "Desktop",
            LocalApiKey.ComputeSecretHash(ApiKey),
            true,
            DateTime.UtcNow,
            null));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _directories);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Temporary cleanup is best effort and does not change endpoint assertions.
        }
    }

    [Fact]
    public async Task Device_start_without_local_key_returns_401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/device/start");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Browser_start_without_local_key_returns_401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/browser/start");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Models_without_local_key_returns_401()
    {
        using var response = await _client.GetAsync("/admin/oauth/codex/models?providerId=missing");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Usage_without_local_key_returns_401()
    {
        using var response = await _client.GetAsync("/admin/oauth/codex/usage?providerId=missing");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Quota_estimate_without_local_key_returns_401()
    {
        using var response = await _client.GetAsync("/admin/oauth/codex/quota-estimate?providerId=missing");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Quota_estimate_with_key_without_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/quota-estimate?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gpt-test", true)]
    [InlineData("gpt-6.3-astra", true)]
    [InlineData("gpt-6.3-astra", false)]
    public async Task Quota_estimate_prefers_saved_price_then_API_reference_and_uses_quota_delta(string modelId, bool customPrice)
    {
        const string providerId = "codex-provider";
        const string accountId = providerId;
        const string providerModelId = "codex-model";
        const string chatGptAccountId = "test-chatgpt-account";
        var now = DateTimeOffset.UtcNow;
        var accountScopeKey = OAuthAccountScopeKey.FromCodexIdentity(chatGptAccountId, "subject")!;
        var resetAt = now.AddHours(3);
        var weeklyResetAt = now.AddDays(6);

        await _repository.UpsertProviderAsync(new StoredProvider(
            providerId,
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
            providerModelId,
            providerId,
            modelId,
            "GPT test",
            "{}",
            true,
            0,
            customPrice ? GatewayConfigurationJson.SerializePricing(new ProviderModelPricing(12m, null, null, null, "CNY")) : null));

        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(
                accountId,
                providerId,
                OAuthProviderKind.Codex,
                "OpenAI account",
                "account@example.test",
                "subject",
                true,
                OAuthAccountState.Ready,
                now.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = chatGptAccountId })),
            new OAuthCredential(accountId, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));

        var history = new SqliteCodexOAuthQuotaHistoryStore(_directories);
        await history.RecordAsync(providerId, accountId, accountScopeKey, new CodexOAuthUsageSnapshot(
            now.AddHours(-2), "limit", "plus",
            new CodexOAuthUsageWindow(10m, 300, resetAt),
            new CodexOAuthUsageWindow(5m, 10_080, weeklyResetAt), null));

        var ledger = new SqliteUsageLedger(_directories);
        await ledger.RecordAsync(new UsageRecord(
            "request-for-estimate",
            now.AddHours(-1),
            modelId,
            false,
            200,
            100,
            [new UsageAttempt(
                providerId,
                providerModelId,
                modelId,
                200,
                true,
                false,
                new UsageTokens(1_000_000, 0, 0, 0, null, 1_000_000),
                20,
                80,
                OAuthAccountScopeKey: accountScopeKey)]));
        await history.RecordAsync(providerId, accountId, accountScopeKey, new CodexOAuthUsageSnapshot(
            DateTimeOffset.UtcNow, "limit", "plus",
            new CodexOAuthUsageWindow(20m, 300, resetAt),
            new CodexOAuthUsageWindow(10m, 10_080, weeklyResetAt), null));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/oauth/codex/quota-estimate?providerId={providerId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var expectedCostCny = customPrice ? 12m : 8m * CurrencyExchangeRates.UsdToCny;
        Assert.Equal(expectedCostCny * 10m, document.RootElement.GetProperty("primary").GetProperty("estimatedCycleLimitCny").GetDecimal());
        Assert.Equal(10m, document.RootElement.GetProperty("primary").GetProperty("observedPercentDelta").GetDecimal());
        Assert.Equal("api_equivalent_reference", document.RootElement.GetProperty("primary").GetProperty("referenceType").GetString());
        Assert.False(document.RootElement.GetProperty("primary").GetProperty("isLowerBound").GetBoolean());
        Assert.Equal("complete", document.RootElement.GetProperty("primary").GetProperty("quality").GetString());
        Assert.Equal("高", document.RootElement.GetProperty("primary").GetProperty("confidence").GetString());
        Assert.True(document.RootElement.GetProperty("primary").GetProperty("observedInterval").TryGetProperty("fromUtc", out _));
        Assert.Equal(expectedCostCny * 20m, document.RootElement.GetProperty("secondary").GetProperty("estimatedCycleLimitCny").GetDecimal());
        Assert.Equal(
            "available",
            document.RootElement.GetProperty("primaryStatus").GetProperty("reasonCode").GetString());
        Assert.Equal(
            "available",
            document.RootElement.GetProperty("secondaryStatus").GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Quota_estimate_returns_window_status_when_no_history_exists()
    {
        const string providerId = "codex-provider";
        const string accountId = providerId;
        var now = DateTimeOffset.UtcNow;

        await _repository.UpsertProviderAsync(new StoredProvider(
            providerId,
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
            "codex-model",
            providerId,
            "gpt-test",
            "GPT test",
            "{}",
            true,
            0,
            GatewayConfigurationJson.SerializePricing(new ProviderModelPricing(12m, null, null, null, "CNY"))));
        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(
                accountId,
                providerId,
                OAuthProviderKind.Codex,
                "OpenAI account",
                "account@example.test",
                "subject",
                true,
                OAuthAccountState.Ready,
                now.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = "test-chatgpt-account" })),
            new OAuthCredential(accountId, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/oauth/codex/quota-estimate?providerId={providerId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(0, document.RootElement.GetProperty("snapshotCount").GetInt32());
        Assert.Equal(
            "no_observations",
            document.RootElement.GetProperty("primaryStatus").GetProperty("reasonCode").GetString());
        Assert.Equal(
            "no_observations",
            document.RootElement.GetProperty("secondaryStatus").GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Quota_estimate_fails_closed_when_codex_identity_is_incomplete()
    {
        const string providerId = "codex-provider";
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertProviderAsync(new StoredProvider(
            providerId,
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));
        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(
                providerId,
                providerId,
                OAuthProviderKind.Codex,
                "OpenAI account",
                "account@example.test",
                null,
                true,
                OAuthAccountState.Ready,
                now.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                "{}"),
            new OAuthCredential(providerId, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/oauth/codex/quota-estimate?providerId={providerId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("oauth_account_identity_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Usage_with_key_without_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/usage?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_test_without_local_key_returns_401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/test")
        {
            Content = new StringContent("{\"providerId\":\"missing\",\"providerModelId\":\"model\",\"testKeys\":[\"Text\"]}", System.Text.Encoding.UTF8, "application/json")
        };

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Model_test_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/test")
        {
            Content = new StringContent("{\"providerId\":\"missing\",\"providerModelId\":\"model\",\"testKeys\":[\"Text\"]}", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Models_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/models?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Device_start_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/device/start?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Browser_start_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/browser/start?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Configuration_status_requires_key_and_returns_redacted_effective_state()
    {
        using var unauthorized = await _client.GetAsync("/admin/oauth/codex/configuration");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/configuration");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"oauthClientConfigured\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"identityConfigured\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"responsesConfigured\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"deviceCodeConfigured\":false", body, StringComparison.Ordinal);
        Assert.DoesNotContain("client_secret", body, StringComparison.OrdinalIgnoreCase);

        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.AuthorizationEndpoint, "https://auth.example/authorize");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.TokenEndpoint, "https://auth.example/token");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientId, "client-id");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UserInfoEndpoint, "https://auth.example/userinfo");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.DeviceAuthorizationEndpoint, "https://auth.example/device");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ResponsesEndpoint, "https://codex.example/responses");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.Originator, "test-originator");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UserAgent, "LLMGateway-Test/1.0");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UseBuiltInDefaults, "false");
        await _app.Services.GetRequiredService<CodexOAuthRuntimeConfiguration>().ReloadAsync();

        using var configuredRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/configuration");
        configuredRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var configuredResponse = await _client.SendAsync(configuredRequest);
        var configuredBody = await configuredResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, configuredResponse.StatusCode);
        Assert.Contains("\"oauthClientConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.Contains("\"deviceCodeConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.Contains("\"identityConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.Contains("\"responsesConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.DoesNotContain("client-id", configuredBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Device_start_with_enabled_provider_but_without_device_override_returns_safe_400()
    {
        await _repository.UpsertProviderAsync(new StoredProvider(
            "codex-provider",
            "OpenAI account",
            string.Empty,
            "dpapi:v1:AA==",
            true,
            0,
            Kind: ProviderKind.CodexOAuth));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/device/start?providerId=codex-provider");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("codex_device_code_endpoint_missing", body, StringComparison.Ordinal);
        Assert.DoesNotContain("invalid.local", body, StringComparison.OrdinalIgnoreCase);
    }

}
