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
        return builder.WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => (request, cancellationToken) =>
            {
                BindState(request);
                if (ResolveState(request)?.Credential is null)
                    return next(request, cancellationToken);

                return FilterProjectToolsAsync(next, request, cancellationToken);
            });
            filters.AddCallToolFilter(next => (request, cancellationToken) =>
            {
                BindState(request);
                if (ResolveState(request)?.Credential is not null &&
                    request.Params is { Name: var toolName } &&
                    !ProjectContextMcpConstants.AllToolNames.Contains(toolName))
                {
                    return ValueTask.FromResult(new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = "Tool " + toolName + " is not accessible with project-scoped credentials." }]
                    });
                }

                return next(request, cancellationToken);
            });
        });
    }

    private static async ValueTask<ListToolsResult> FilterProjectToolsAsync(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next,
        RequestContext<ListToolsRequestParams> request,
        CancellationToken cancellationToken)
    {
        var result = await next(request, cancellationToken).ConfigureAwait(false);
        var tools = result.Tools
            .Where(tool => ProjectContextMcpConstants.AllToolNames.Contains(tool.Name))
            .ToArray();
        return tools.Length == result.Tools.Count ? result : new ListToolsResult
        {
            Tools = tools,
            NextCursor = result.NextCursor,
            TimeToLive = result.TimeToLive,
            CacheScope = result.CacheScope
        };
    }

    private static void BindState<TParams>(RequestContext<TParams> request)
    {
        if (request.Items.ContainsKey(typeof(ProjectContextMcpCredentialState).FullName!))
            return;

        var httpContext = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
        if (httpContext?.Items.TryGetValue(typeof(ProjectContextMcpCredentialState).FullName!, out var item) == true &&
            item is ProjectContextMcpCredentialState state)
        {
            request.Items[typeof(ProjectContextMcpCredentialState).FullName!] = state;
        }
    }

    private static ProjectContextMcpCredentialState? ResolveState<TParams>(RequestContext<TParams> request)
    {
        BindState(request);
        return request.Items.TryGetValue(typeof(ProjectContextMcpCredentialState).FullName!, out var item) &&
            item is ProjectContextMcpCredentialState state
            ? state
            : ProjectContextMcpAccessFilter.CurrentState;
    }
}
