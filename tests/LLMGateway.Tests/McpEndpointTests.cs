using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LLMGateway.Tests;

/// <summary>
/// MCP /mcp 端点冒烟：鉴权 401 + 有效 Key 走通 JSON-RPC 握手。
/// 使用临时数据目录，不触碰真实 %LOCALAPPDATA%\LLMGateway。
/// </summary>
public sealed class McpEndpointTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-mcp-tests-" + Guid.NewGuid().ToString("N"));
    private LocalAppDataDirectoryProvider _dataDirectories = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        var repository = new SqliteGatewayConfigurationRepository(_dataDirectories);
        await repository.InitializeAsync();
        // 先写 Key 再启动 host：GatewayRuntimeInitializer 启动时加载快照，鉴权读的是运行时快照。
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
            // 临时目录清理失败不影响测试结论。
        }
    }

    [Fact]
    public async Task Mcp_WithoutKey_Returns401()
    {
        var response = await _client.GetAsync("/mcp");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Mcp_WithFakeKey_Returns401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "definitely-wrong");
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Mcp_WithValidKey_InitializeSucceeds()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-test");
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Content = new StringContent("""
            {
              "jsonrpc": "2.0",
              "id": 1,
              "method": "initialize",
              "params": {
                "protocolVersion": "2025-06-18",
                "capabilities": {},
                "clientInfo": { "name": "gateway-test", "version": "1.0" }
              }
            }
            """, Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("jsonrpc", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("serverInfo", body, StringComparison.OrdinalIgnoreCase);
    }
}
