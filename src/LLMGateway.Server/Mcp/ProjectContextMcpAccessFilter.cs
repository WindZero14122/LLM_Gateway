using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Server.Mcp;

public sealed class ProjectContextMcpCredentialState
{
    public ContextCredential? Credential { get; init; }
    public UnboundMcpCredential? UnboundCredential { get; init; }
    public string? WorkspaceId { get; init; }
    public McpToolGroup? Group { get; init; }
}


public static class ProjectContextMcpAccessFilter
{
    private static readonly AsyncLocal<ProjectContextMcpCredentialState?> CurrentStateHolder = new();

    public static ContextCredential? CurrentCredential => CurrentStateHolder.Value?.Credential;

    public static string? CurrentWorkspaceId => CurrentStateHolder.Value?.WorkspaceId;

    public static ProjectContextMcpCredentialState? CurrentState => CurrentStateHolder.Value;

    public static async Task HandleMcpRequestAsync(HttpContext context, Func<Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var route = context.GetEndpoint()?.Metadata.GetMetadata<McpRoute>() ?? McpEndpoint.FindRoute(context.Request.Path.Value);
        if (route is null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var configuration = context.RequestServices.GetRequiredService<GatewayRuntimeConfiguration>();
        if (!configuration.McpEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync("{\"error\":\"mcp_disabled\",\"hint\":\"enable MCP Server in the MCP management section on the Connections page\"}").ConfigureAwait(false);
            return;
        }

        var authHeader = context.Request.Headers.Authorization.ToString().Trim();
        var token = string.Empty;
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader["Bearer ".Length..].Trim();
        }
        else if (context.Request.Headers.TryGetValue("x-api-key", out var apiKeyHeader))
        {
            token = apiKeyHeader.ToString().Trim();
        }

        if (string.IsNullOrEmpty(token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync("{\"error\":\"unauthorized\",\"hint\":\"send Authorization: Bearer <Local API Key or Project Credential>\"}").ConfigureAwait(false);
            return;
        }

        var isUnbound = token.StartsWith(ProjectContextConstants.UnboundCredentialPrefix, StringComparison.Ordinal);
        if (token.StartsWith(ProjectContextConstants.ProjectCredentialPrefix, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "legacy_project_credential_retired",
                hint = "Generate a new Project Memory MCP credential in Gateway, then select the project when opening context." }, context.RequestAborted);
            return;
        }
        if (isUnbound != (route.Group == McpToolGroup.ProjectMemory))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "mcp_credential_kind_mismatch" }, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        UnboundMcpCredential? unbound = null;
        if (isUnbound)
        {
            var repository = context.RequestServices.GetRequiredService<IProjectContextRepository>();
            unbound = await repository.GetUnboundCredentialByHashAsync(
                ProjectContextCredentialService.ComputeKeyHash(token), context.RequestAborted).ConfigureAwait(false);
            if (unbound is null || (unbound.ExpiresAtUtc.HasValue && unbound.ExpiresAtUtc <= DateTime.UtcNow))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "invalid_project_credential" }, context.RequestAborted).ConfigureAwait(false);
                return;
            }
        }
        else
        {
            var authenticator = context.RequestServices.GetRequiredService<GatewayAuthenticator>();
            var result = await (route.Group is null
                ? authenticator.AuthenticateAsync(context.Request, context.RequestAborted)
                : authenticator.AuthenticateLocalApiKeyAsync(context.Request, context.RequestAborted)).ConfigureAwait(false);
            if (!result.IsAuthenticated)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync("{\"error\":\"unauthorized\",\"hint\":\"send Authorization: Bearer <Local API Key>\"}").ConfigureAwait(false);
                return;
            }
        }

        var state = new ProjectContextMcpCredentialState
        {
            Group = route.Group,
            UnboundCredential = unbound
        };
        context.Items[typeof(ProjectContextMcpCredentialState).FullName!] = state;

        var previous = CurrentStateHolder.Value;
        CurrentStateHolder.Value = state;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            CurrentStateHolder.Value = previous;
        }
    }
}
