using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;

namespace LLMGateway.Tests;

public sealed class ResponsesEndpointTests : IAsyncLifetime
{
    private const long MaxRequestBodyBytes = 20L * 1024 * 1024;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-responses-tests-" + Guid.NewGuid().ToString("N"));
    private LocalAppDataDirectoryProvider _dataDirectories = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        var repository = new SqliteGatewayConfigurationRepository(_dataDirectories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "test-key", "Desktop", LocalApiKey.ComputeSecretHash("sk-local-test"), true, DateTime.UtcNow, null));
        // Legacy values are intentionally ignored; Responses follows the gateway process lifecycle.
        await repository.SetAppSettingAsync("ResponsesProtocol", "false");

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _dataDirectories);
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
    public async Task Responses_endpoint_is_available_when_legacy_switch_is_false()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-test");

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_request", body, StringComparison.Ordinal);
        Assert.DoesNotContain("responses_disabled", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_api_key_oversized_request_keeps_413_and_structured_details()
    {
        var (statusCode, error) = await ResponsesOversizeTestSupport.SendOversizedAsync(
            _app.Services, "Bearer sk-local-test", accountHeader: null, MaxRequestBodyBytes + 1);

        Assert.Equal((int)HttpStatusCode.RequestEntityTooLarge, statusCode);
        Assert.Equal("request_too_large", error.GetProperty("code").GetString());
        var details = error.GetProperty("details");
        Assert.Equal("request_too_large", details.GetProperty("gateway_code").GetString());
        Assert.Equal(MaxRequestBodyBytes, details.GetProperty("limit_bytes").GetInt64());
        Assert.Equal(MaxRequestBodyBytes + 1, details.GetProperty("observed_bytes_lower_bound").GetInt64());
        Assert.Equal("content_length", details.GetProperty("failure_phase").GetString());
        Assert.False(details.GetProperty("retry_after_compaction").GetBoolean());
    }
}
