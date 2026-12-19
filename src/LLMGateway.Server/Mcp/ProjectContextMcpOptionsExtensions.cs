using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

public static class ProjectContextMcpOptionsExtensions
{
    public static IMcpServerBuilder WithProjectContextAccessFilters(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddHttpContextAccessor();
        return builder.WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => (request, cancellationToken) =>
            {
                var context = ResolveContext(request);
                var state = ResolveState(context);
                return FilterToolsAsync(next, request, context, state, cancellationToken);
            });
            filters.AddCallToolFilter(next => (request, cancellationToken) =>
            {
                var context = ResolveContext(request);
                var state = ResolveState(context);
                var toolName = request.Params?.Name;
                if (state is null || (toolName is not null && !IsAllowed(context, state, toolName)))
                {
                    return ValueTask.FromResult(new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = state switch
                        {
                            { Group: not null } => "Tool is not accessible in this MCP group.",
                            { Credential: not null } => $"Tool {toolName} is not accessible with project-scoped credentials.",
                            _ => "Tool is not accessible without MCP authorization."
                        } }]
                    });
                }

                return next(request, cancellationToken);
            });
        });
    }

    private static async ValueTask<ListToolsResult> FilterToolsAsync(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next,
        RequestContext<ListToolsRequestParams> request,
        HttpContext? context,
        ProjectContextMcpCredentialState? state,
        CancellationToken cancellationToken)
    {
        if (state is null)
            return new ListToolsResult { Tools = [] };

        var result = await next(request, cancellationToken).ConfigureAwait(false);
        var tools = result.Tools
            .Where(tool => IsAllowed(context, state, tool.Name))
            .ToArray();
        return tools.Length == result.Tools.Count ? result : new ListToolsResult
        {
            Tools = tools,
            NextCursor = result.NextCursor,
            TimeToLive = result.TimeToLive,
            CacheScope = result.CacheScope
        };
    }

    private static bool IsAllowed(HttpContext? context, ProjectContextMcpCredentialState state, string name)
    {
        if (string.Equals(name, ProgressCheckTools.StopToolName, StringComparison.OrdinalIgnoreCase))
            return ProgressCheckTools.IsAllowed(context, state);

        if (ProjectContextMcpConstants.AllToolNames.Contains(name))
            return state.UnboundCredential is not null && state.Group == McpToolGroup.ProjectMemory;

        return state.UnboundCredential is null &&
            (state.Group is not { } group || McpManagementCatalog.IsToolInGroup(group, name));
    }

    private static HttpContext? ResolveContext<TParams>(RequestContext<TParams> request)
        => request.Services?.GetService<IHttpContextAccessor>()?.HttpContext;

    private static ProjectContextMcpCredentialState? ResolveState(HttpContext? context)
        => context?.Items.TryGetValue(typeof(ProjectContextMcpCredentialState).FullName!, out var item) == true
            ? item as ProjectContextMcpCredentialState
            : null;
}
