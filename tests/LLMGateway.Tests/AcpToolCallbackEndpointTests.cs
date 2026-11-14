using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.Acp;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LLMGateway.Tests;

public sealed class AcpToolCallbackEndpointTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgateway-acp-callback-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private AcpPendingStore _pending = null!;

    public async Task InitializeAsync()
    {
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", _root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "ACP callback test", LocalApiKey.ComputeSecretHash("sk-callback-test"), true, DateTime.UtcNow, null));
        _app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        await _app.StartAsync();
        _pending = _app.Services.GetRequiredService<AcpPendingStore>();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public async Task Callback_requires_bridge_token_and_returns_gateway_result()
    {
        var bridge = _pending.RegisterBridge("caller", "response", ["echo"]);
        var request = PostAsync(bridge.PendingId, bridge.CallbackToken, "echo", """{"text":"hello"}""");
        var invocation = await WaitForInvocationAsync(bridge.PendingId);
        Assert.True(_pending.TrySubmitToolResult(bridge.PendingId, "caller", invocation.CallId, new AcpToolResult("ok", false)));

        using var response = await request;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("isError").GetBoolean());
        Assert.Equal("ok", Assert.Single(body.RootElement.GetProperty("content").EnumerateArray()).GetProperty("text").GetString());
    }

    [Fact]
    public async Task Callback_rejects_bad_token_unknown_tool_and_public_key_authentication()
    {
        var bridge = _pending.RegisterBridge("caller", "response", ["echo"]);
        using (var wrong = await PostAsync(bridge.PendingId, new string('x', 64), "echo", "{}"))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        using (var unknown = await PostAsync(bridge.PendingId, bridge.CallbackToken, "other", "{}"))
            Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);

        using var publicRequest = new HttpRequestMessage(HttpMethod.Post, AcpToolCallbackEndpoints.Route);
        publicRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "sk-callback-test");
        publicRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var publicResponse = await _client.SendAsync(publicRequest);
        Assert.Equal(HttpStatusCode.BadRequest, publicResponse.StatusCode);
    }

    [Fact]
    public async Task Callback_rejects_invalid_json_and_expired_bridge()
    {
        var expired = new AcpPendingStore(ttl: TimeSpan.FromMilliseconds(1));
        var registration = expired.RegisterBridge("caller", "response", ["echo"]);
        await Task.Delay(20);
        using (var invalid = await _client.PostAsync(AcpToolCallbackEndpoints.Route, new StringContent("{\"", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var response = await PostAsync(registration.PendingId, registration.CallbackToken, "echo", "{}");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Pending_store_rejects_wrong_partition_and_duplicate_result()
    {
        var bridge = _pending.RegisterBridge("caller", "response", ["echo"]);
        var invocation = _pending.TryAcceptToolCall(bridge.PendingId, bridge.CallbackToken, "echo", "{}")!;
        Assert.False(_pending.TrySubmitToolResult(bridge.PendingId, "other", invocation.CallId, new AcpToolResult("nope", false)));
        Assert.True(_pending.TrySubmitToolResult(bridge.PendingId, "caller", invocation.CallId, new AcpToolResult("yes", false)));
        Assert.False(_pending.TrySubmitToolResult(bridge.PendingId, "caller", invocation.CallId, new AcpToolResult("again", false)));
    }

    private async Task<HttpResponseMessage> PostAsync(string pendingId, string token, string toolName, string arguments)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, AcpToolCallbackEndpoints.Route);
        request.Headers.TryAddWithoutValidation("X-Acp-Bridge-Token", token);
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            pendingId,
            toolName,
            arguments = JsonDocument.Parse(arguments).RootElement.Clone()
        }), Encoding.UTF8, "application/json");
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private async Task<AcpToolInvocation> WaitForInvocationAsync(string pendingId)
    {
        for (var i = 0; i < 100; i++)
        {
            var snapshot = _pending.TryGet(pendingId, "caller");
            if (snapshot is { Calls.Count: > 0 })
            {
                var call = snapshot.Calls[^1];
                var invocation = _pending.TryGetInvocation(pendingId, "caller", call.CallId);
                if (invocation is not null) return invocation;
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("No pending tool invocation arrived.");
    }
}
