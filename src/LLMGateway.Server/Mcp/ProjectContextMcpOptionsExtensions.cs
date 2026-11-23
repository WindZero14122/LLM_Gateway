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
                var state = ResolveState(request);
                if (state is { Credential: null, Group: null })
                    return next(request, cancellationToken);

                return FilterToolsAsync(next, request, state, cancellationToken);
            });
            filters.AddCallToolFilter(next => (request, cancellationToken) =>
            {
                var state = ResolveState(request);
                var toolName = request.Params?.Name;
                if (state is null || (toolName is not null && !IsAllowed(state, toolName)))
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
        ProjectContextMcpCredentialState? state,
        CancellationToken cancellationToken)
    {
        if (state is null)
            return new ListToolsResult { Tools = [] };

        var result = await next(request, cancellationToken).ConfigureAwait(false);
        var tools = result.Tools
            .Where(tool => IsAllowed(state, tool.Name))
            .ToArray();
        return tools.Length == result.Tools.Count ? result : new ListToolsResult
        {
            Tools = tools,
            NextCursor = result.NextCursor,
            TimeToLive = result.TimeToLive,
            CacheScope = result.CacheScope
        };
    }

    private static bool IsAllowed(ProjectContextMcpCredentialState state, string name) =>
        (state.Credential is null || ProjectContextMcpConstants.AllToolNames.Contains(name)) &&
        (state.Group is not { } group || McpManagementCatalog.IsToolInGroup(group, name));

    private static ProjectContextMcpCredentialState? ResolveState<TParams>(RequestContext<TParams> request)
    {
        var httpContext = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
        return httpContext?.Items.TryGetValue(typeof(ProjectContextMcpCredentialState).FullName!, out var item) == true
            ? item as ProjectContextMcpCredentialState
            : null;
    }
}
