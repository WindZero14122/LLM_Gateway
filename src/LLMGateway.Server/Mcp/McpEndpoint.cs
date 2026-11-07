using Microsoft.AspNetCore.Builder;

namespace LLMGateway.Server.Mcp;

/// <summary>
/// Mounts the MCP server (Streamable HTTP) at /mcp and protects it with the
/// Local API Key or Project-scoped credential check.
/// </summary>
public static class McpEndpoint
{
    public static void MapMcpEndpoint(this WebApplication app)
    {
        // /mcp 前置鉴权与权限隔离中间件：支持 Bearer Local API Key 与 sk-project- 凭据。
        app.Use(ProjectContextMcpAccessFilter.HandleMcpRequestAsync);
        app.MapMcp("/mcp");
    }
}