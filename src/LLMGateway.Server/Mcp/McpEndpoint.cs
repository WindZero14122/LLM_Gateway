using Microsoft.AspNetCore.Builder;

namespace LLMGateway.Server.Mcp;

internal sealed record McpRoute(McpToolGroup? Group = null);

/// <summary>
/// Mounts the MCP server (Streamable HTTP) at /mcp and protects it with the
/// Local API Key or Project-scoped credential check.
/// </summary>
public static class McpEndpoint
{
    private static readonly McpRoute LegacyRoute = new();
    private static readonly (string Path, McpRoute Route)[] GroupRoutes = Enum.GetValues<McpToolGroup>()
        .Select(group => (McpManagementCatalog.GetGroupConnection(group).Path, new McpRoute(group)))
        .ToArray();

    public static void MapMcpEndpoint(this WebApplication app)
    {
        // /mcp 前置鉴权与权限隔离中间件：支持 Bearer Local API Key 与 sk-project- 凭据。
        app.Use(ProjectContextMcpAccessFilter.HandleMcpRequestAsync);
        app.MapMcp("/mcp").WithMetadata(LegacyRoute);
        foreach (var (path, route) in GroupRoutes)
            app.MapMcp(path).WithMetadata(route);
    }

    internal static McpRoute? FindRoute(string? path)
    {
        // The framework's 405 endpoint has no MCP metadata; authenticate known paths first.
        var normalized = path?.TrimEnd('/');
        if (string.Equals(normalized, "/mcp", StringComparison.OrdinalIgnoreCase))
            return LegacyRoute;

        foreach (var (groupPath, route) in GroupRoutes)
        {
            if (string.Equals(normalized, groupPath, StringComparison.OrdinalIgnoreCase))
                return route;
        }
        return null;
    }
}
