using System.Net;
using System.Text.Json;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class GeminiDeveloperToolsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("invalid", false)]
    [InlineData("true", true)]
    public async Task StatusIsUncachedAndDefaultsToDisabled(string? setting, bool enabled)
    {
        var context = CreateContext();
        var result = await GeminiDeveloperToolsEndpoints.GetStatusAsync(context, (key, _) =>
        {
            Assert.Equal(GeminiDeveloperToolsEndpoints.SettingKey, key);
            return Task.FromResult(setting);
        });

        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        var data = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal("llm-gateway-gemini-dev-v1", data.GetProperty("protocol").GetString());
        Assert.Equal(enabled, data.GetProperty("enabled").GetBoolean());
        Assert.Equal(2, data.EnumerateObject().Count());
    }

    [Theory]
    [InlineData("192.0.2.1", "127.0.0.1", "127.0.0.1:8317", false)]
    [InlineData("127.0.0.1", "192.0.2.1", "127.0.0.1:8317", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "example.test:8317", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "127.0.0.1:8317", true)]
    public async Task OutOfScopeRequestsDoNotReadSettings(string remote, string local, string host, bool origin)
    {
        var context = CreateContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Connection.LocalIpAddress = IPAddress.Parse(local);
        context.Request.Host = new HostString(host);
        if (origin)
            context.Request.Headers.Origin = "https://example.test";

        var result = await GeminiDeveloperToolsEndpoints.GetStatusAsync(context,
            (_, _) => throw new InvalidOperationException("Unexpected settings access."));

        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    private static DefaultHttpContext CreateContext()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Request.Host = new HostString("127.0.0.1", 8317);
        return context;
    }
}
