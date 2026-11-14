using LLMGateway.Server;
using LLMGateway.Server.Acp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class AcpToolCallbackTimeoutTests
{
    [Fact]
    public async Task Timed_out_callback_cancels_the_invocation_and_returns_504()
    {
        var pending = new AcpPendingStore();
        var bridge = pending.RegisterBridge("caller", "response", ["echo"]);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        context.Request.ContentType = "application/json";
        context.Request.Headers["X-Acp-Bridge-Token"] = bridge.CallbackToken;
        context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
        {
            pendingId = bridge.PendingId,
            toolName = "echo",
            arguments = new { text = "hello" }
        })));
        context.Response.Body = new MemoryStream();
        await AcpToolCallbackEndpoints.HandleAsync(context, pending, TimeSpan.FromMilliseconds(30), CancellationToken.None);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, context.Response.StatusCode);
        var snapshot = pending.TryGet(bridge.PendingId, "caller");
        Assert.NotNull(snapshot);
        var call = Assert.Single(snapshot.Calls);
        Assert.Null(pending.TryGetInvocation(bridge.PendingId, "caller", call.CallId));
        Assert.False(pending.TrySubmitToolResult(bridge.PendingId, "caller", call.CallId, new AcpToolResult("late", false)));
    }

    [Fact]
    public async Task Callback_rejects_chunked_and_compressed_oversize_using_the_bounded_reader()
    {
        var pending = new AcpPendingStore();
        var bridge = pending.RegisterBridge("caller", "response", ["echo"]);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        context.Request.ContentType = "application/json";
        context.Request.Headers["X-Acp-Bridge-Token"] = bridge.CallbackToken;
        context.Request.Headers.TransferEncoding = "chunked";
        context.Request.Body = new MemoryStream(new byte[2 * 1024 * 1024 + 1]);
        context.Response.Body = new MemoryStream();
        await AcpToolCallbackEndpoints.HandleAsync(context, pending, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
        Assert.Empty(pending.TryGet(bridge.PendingId, "caller")!.Calls);
    }
}
