using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;

namespace LLMGateway.Tests;

public sealed class SearchEndpointsTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-search-tests-" + Guid.NewGuid().ToString("N"));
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

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _dataDirectories);
        await _app.StartAsync();
        var baseUrl = _app.Urls.First();
        _client = new HttpClient { BaseAddress = new Uri(baseUrl) };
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
    public async Task SearchMessages_WithoutKey_Returns401()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/search/messages")
        {
            Content = new StringContent("{\"messages\":[]}", Encoding.UTF8, "application/json")
        };
        var response = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SearchMessages_WithMismatchedHeaders_Returns401()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/search/messages")
        {
            Content = new StringContent("{\"messages\":[]}", Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-test");
        req.Headers.Add("x-api-key", "another-key");
        var response = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SearchMessages_WithValidKeyAndNoProviders_Returns503()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/search/messages")
        {
            Content = new StringContent("{\"model\":\"deepseek-v4-flash\",\"messages\":[{\"role\":\"user\",\"content\":\"Perform a web search for the query: test\"}]}", Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", "sk-local-test");
        var response = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Search_WithoutKey_Returns401()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/search")
        {
            Content = new StringContent("{\"query\":\"test\"}", Encoding.UTF8, "application/json")
        };
        var response = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Search_WithValidKey_NoProviders_Returns503()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/search")
        {
            Content = new StringContent("{\"query\":\"test\"}", Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-test");
        var response = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("no_search_providers", body);
    }

    [Fact]
    public async Task Search_GetEndpoint_WithValidKey_NoProviders_Returns503()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/search?q=test");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-test");
        var response = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
