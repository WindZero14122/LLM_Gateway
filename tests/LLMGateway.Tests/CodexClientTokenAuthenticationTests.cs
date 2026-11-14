using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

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
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly string _trustedToken = CodexClientTokenFactory.Create();
    private SqliteOAuthCredentialRepository _oauthRepository = null!;

    public async Task InitializeAsync()
    {
        _directories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        var repository = new SqliteGatewayConfigurationRepository(_directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "auth-test-key",
            "Authentication tests",
            LocalApiKey.ComputeSecretHash(RawLocalApiKey),
            true,
            DateTime.UtcNow,
            null));
        await repository.SetAppSettingAsync("Codex.AcceptClientToken", "true");
        await repository.UpsertProviderAsync(new StoredProvider("auth-provider", "Auth test", "", "", true, 0, Kind: ProviderKind.CodexOAuth));
        _oauthRepository = new SqliteOAuthCredentialRepository(_directories);
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var account = new OAuthAccount(CodexClientTokenFactory.AccountId, "auth-provider", OAuthProviderKind.Codex,
            "Test", null, null, true, OAuthAccountState.Ready, expires, null, null, null, null, null, "{}");
        await _oauthRepository.SaveAsync(account, new OAuthCredential(account.Id, new OAuthSecretProtector().Protect(_trustedToken),
            null, null, "Bearer", expires, null, 1));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _directories);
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

    [Fact]
    public async Task An_oversized_codex_client_request_is_a_recoverable_context_limit()
    {
        const long maxRequestBodyBytes = 20L * 1024 * 1024;
        var (statusCode, error) = await ResponsesOversizeTestSupport.SendOversizedAsync(
            _app.Services, "Bearer " + _trustedToken, CodexClientTokenFactory.AccountId, maxRequestBodyBytes + 1);

        Assert.Equal((int)HttpStatusCode.BadRequest, statusCode);
        Assert.Equal("context_length_exceeded", error.GetProperty("code").GetString());
        var details = error.GetProperty("details");
        Assert.Equal("request_too_large", details.GetProperty("gateway_code").GetString());
        Assert.Equal(maxRequestBodyBytes, details.GetProperty("limit_bytes").GetInt64());
        Assert.Equal(maxRequestBodyBytes + 1, details.GetProperty("observed_bytes_lower_bound").GetInt64());
        Assert.Equal("content_length", details.GetProperty("failure_phase").GetString());
        Assert.True(details.GetProperty("retry_after_compaction").GetBoolean());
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

    [Fact]
    public async Task A_forged_signature_with_matching_account_claims_is_unauthorized()
    {
        var forged = _trustedToken[..(_trustedToken.LastIndexOf('.') + 1)] + "forged";
        using var response = await PostResponsesAsync(forged, CodexClientTokenFactory.AccountId);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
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
        Assert.Equal(GatewayAuthenticationPartition.ForCodexClientToken(CodexClientTokenFactory.AccountId), codexPartition);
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

