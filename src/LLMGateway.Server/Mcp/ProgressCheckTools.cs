using System.ComponentModel;
using System.Net;
using LLMGateway.Server.ProgressChecks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

[McpServerToolType]
public sealed class ProgressCheckTools(ProgressCheckController progressChecks, IHttpContextAccessor httpContext)
{
    public const string StopToolName = "stop_progress_checks";

    [McpServerTool(Name = StopToolName, Title = "Stop Progress Checks", Idempotent = true)]
    [Description("Disarm the desktop progress check timer. No new send can begin. If status is stopping, a send begun before the stop is still settling; retry to confirm it has settled.")]
    public async Task<CallToolResult> StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAllowed(httpContext.HttpContext, ProjectContextMcpAccessFilter.CurrentState))
        {
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = "Progress check control requires a local MCP connection." }]
            };
        }

        var stopped = await progressChecks.StopAsync(cancellationToken).ConfigureAwait(false) == ProgressCheckState.Stopped;
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = stopped ? "stopped" : "stopping" }]
        };
    }

    internal static bool IsAllowed(HttpContext? context, ProjectContextMcpCredentialState? state)
    {
        if (context is null || state is not { Credential: null, Group: null } ||
            !string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/mcp", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Headers.ContainsKey("Origin") ||
            context.Connection.RemoteIpAddress is not { } address ||
            !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
        {
            return false;
        }

        return GatewayAuthenticationPartitionAccessor.Get(context)?.IsLocalApiKey == true;
    }
}
