using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Server.Mcp;

/// <summary>
/// Mounts the MCP server (Streamable HTTP) at /mcp and protects it with the
/// same Local API Key check used by the /v1/* endpoints.
/// </summary>
public static class McpEndpoint
{
    public static void MapMcpEndpoint(this WebApplication app)
    {
        // /mcp 前置鉴权 middleware：与 /v1/* 一致，Bearer Local API Key。
        // 不依赖 SDK 内置 auth，走 ASP.NET Core 管道标准机制。
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (!path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            // MCP 总开关（app_settings "Mcp.Enabled"，UI「模型选择器」页识图卡片右侧开关）。
            var configuration = context.RequestServices.GetRequiredService<GatewayRuntimeConfiguration>();
            if (!configuration.McpEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("{\"error\":\"mcp_disabled\",\"hint\":\"enable MCP Server in the model selector page\"}").ConfigureAwait(false);
                return;
            }

            var authenticator = context.RequestServices.GetRequiredService<GatewayAuthenticator>();
            var result = await authenticator.AuthenticateAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
            if (!result.IsAuthenticated)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("{\"error\":\"unauthorized\",\"hint\":\"send Authorization: Bearer <Local API Key>\"}").ConfigureAwait(false);
                return;
            }

            await next().ConfigureAwait(false);
        });

        app.MapMcp("/mcp");
    }
}
