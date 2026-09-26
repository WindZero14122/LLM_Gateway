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
        var response = await PostResponsesAsync(CodexClientTokenFactory.Create(), CodexClientTokenFactory.AccountId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("model_not_found", body, StringComparison.Ordinal);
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
}

