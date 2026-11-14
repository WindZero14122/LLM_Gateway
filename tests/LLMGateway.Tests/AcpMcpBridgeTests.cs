using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LLMGateway.Tests;

public sealed class AcpMcpBridgeTests : IAsyncLifetime
{
    private const string CallbackToken = "acp-bridge-test-token-0123456789abcdef0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgateway-acp-bridge-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<CapturedCall> _calls = new();
    private WebApplication _callback = null!;
    private string _toolsPath = null!;
    private Process? _process;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _toolsPath = Path.Combine(_root, "tools.json");
        await File.WriteAllTextAsync(_toolsPath, """
            [{"name":"echo","description":"Echo","inputSchema":{"type":"object","properties":{"text":{"type":"string"}},"required":["text"],"additionalProperties":false}}]
            """);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _callback = builder.Build();
        _callback.MapPost("/callback", async (HttpContext context) =>
        {
            var body = await JsonNode.ParseAsync(context.Request.Body);
            _calls.Enqueue(new CapturedCall(context.Request.Headers["X-Acp-Bridge-Token"].ToString(), body!.ToJsonString()));
            if (context.Request.Headers["X-Acp-Bridge-Token"] != CallbackToken)
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            if (body?["toolName"]?.GetValue<string>() == "echo" && body["arguments"]?["text"]?.GetValue<string>() == "fail")
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            return Results.Json(new { content = new[] { new { type = "text", text = body!["arguments"]!["text"]!.GetValue<string>() } }, isError = false });
        });
        await _callback.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_process is { HasExited: false }) { try { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); } catch { } }
        _process?.Dispose();
        if (_callback is not null) { await _callback.StopAsync(); await _callback.DisposeAsync(); }
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public async Task Stdio_bridge_supports_protocol_and_routes_declared_calls_only()
    {
        Start("--tools", _toolsPath, "--pending", "pending-1");
        await SendAsync(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test" } } });
        var initialized = await ReadAsync();
        Assert.Equal("2025-06-18", initialized.GetProperty("result").GetProperty("protocolVersion").GetString());

        await SendAsync(new { jsonrpc = "2.0", id = 2, method = "tools/list", @params = new { } });
        var listed = await ReadAsync();
        Assert.Equal("echo", Assert.Single(listed.GetProperty("result").GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());

        await SendAsync(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "echo", arguments = new { text = "hello" } } });
        var called = await ReadAsync();
        Assert.False(called.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal("hello", Assert.Single(called.GetProperty("result").GetProperty("content").EnumerateArray()).GetProperty("text").GetString());
        var request = Assert.Single(_calls);
        Assert.Equal(CallbackToken, request.Token);
        using (var payload = JsonDocument.Parse(request.Body))
        {
            Assert.Equal("pending-1", payload.RootElement.GetProperty("pendingId").GetString());
            Assert.Equal("echo", payload.RootElement.GetProperty("toolName").GetString());
            Assert.Equal("hello", payload.RootElement.GetProperty("arguments").GetProperty("text").GetString());
        }
        Assert.DoesNotContain(CallbackToken, string.Join(' ', _process!.StartInfo.ArgumentList));

        await SendAsync(new { jsonrpc = "2.0", id = 4, method = "tools/call", @params = new { name = "undeclared", arguments = new { } } });
        var invalid = await ReadAsync();
        Assert.Equal(-32602, invalid.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Single(_calls);

        await SendAsync(new { jsonrpc = "2.0", id = 5, method = "tools/call", @params = new { name = "echo", arguments = new { text = "fail" } } });
        var failed = await ReadAsync();
        Assert.True(failed.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.DoesNotContain("502", failed.GetRawText());

        await SendAsync(new { jsonrpc = "2.0", id = 6, method = "ping", @params = new { } });
        Assert.True((await ReadAsync()).GetProperty("result").ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public async Task Stdio_bridge_rejects_invalid_configuration_tools_and_requests()
    {
        var duplicatePath = Path.Combine(_root, "duplicate.json");
        await File.WriteAllTextAsync(duplicatePath, """[{"name":"x","inputSchema":{}},{"name":"x","inputSchema":{}}]""");
        await AssertRejectedAsync("--tools", duplicatePath, "--pending", "pending-1");

        await File.WriteAllTextAsync(_toolsPath, """[{"name":"bad name","inputSchema":{}}]""");
        await AssertRejectedAsync("--tools", _toolsPath, "--pending", "pending-1");

        await File.WriteAllTextAsync(_toolsPath, """[{"name":"echo","inputSchema":{}}]""");
        Start("--tools", _toolsPath, "--pending", "pending-1");
        await SendRawAsync("{");
        Assert.Equal(-32700, (await ReadAsync()).GetProperty("error").GetProperty("code").GetInt32());
        await SendRawAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"nope\"}");
        Assert.Equal(-32601, (await ReadAsync()).GetProperty("error").GetProperty("code").GetInt32());
        await SendAsync(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "echo", arguments = Array.Empty<object>() } });
        Assert.Equal(-32602, (await ReadAsync()).GetProperty("error").GetProperty("code").GetInt32());
    }

    private void Start(params string[] bridgeArguments)
    {
        var bridge = Path.Combine(AppContext.BaseDirectory, "AcpMcpBridge", "LLMGateway.AcpMcpBridge.dll");
        Assert.True(File.Exists(bridge), bridge);
        var start = new ProcessStartInfo(FindDotnet())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add(bridge);
        foreach (var item in bridgeArguments) start.ArgumentList.Add(item);
        start.ArgumentList.Add("--endpoint");
        start.ArgumentList.Add(_callback.Urls.First() + "/callback");
        start.Environment["LLMGATEWAY_ACP_BRIDGE_TOKEN"] = CallbackToken;
        _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start ACP MCP bridge.");
    }

    private async Task SendAsync(object value) => await SendRawAsync(JsonSerializer.Serialize(value));
    private async Task SendRawAsync(string value) { await _process!.StandardInput.WriteLineAsync(value); await _process.StandardInput.FlushAsync(); }
    private async Task<JsonElement> ReadAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var line = await _process!.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new InvalidOperationException("Bridge closed stdout.");
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static string FindDotnet()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (host is not null && File.Exists(host)) return host;
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (File.Exists(Path.Combine(path, name))) return Path.GetFullPath(Path.Combine(path, name));
        throw new InvalidOperationException("dotnet host unavailable");
    }

    private sealed record CapturedCall(string Token, string Body);

    private static async Task AssertRejectedAsync(params string[] arguments)
    {
        var bridge = Path.Combine(AppContext.BaseDirectory, "AcpMcpBridge", "LLMGateway.AcpMcpBridge.dll");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(bridge);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--endpoint");
        start.ArgumentList.Add("http://127.0.0.1:1/callback");
        start.Environment["LLMGATEWAY_ACP_BRIDGE_TOKEN"] = "acp-bridge-test-token-0123456789abcdef0123456789";
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        if (process.ExitCode == 0) throw new Xunit.Sdk.XunitException("Bridge accepted invalid configuration.");
    }
}


