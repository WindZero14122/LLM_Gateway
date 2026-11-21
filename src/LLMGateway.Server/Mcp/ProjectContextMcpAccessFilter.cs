using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Server.Mcp;

public sealed class ProjectContextMcpCredentialState
{
    public ContextCredential? Credential { get; init; }
    public string? WorkspaceId { get; init; }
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

        var path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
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

        ContextCredential? projectCredential = null;
        if (token.StartsWith(ProjectContextConstants.ProjectCredentialPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var repository = context.RequestServices.GetRequiredService<IProjectContextRepository>();
            var keyHash = ProjectContextCredentialService.ComputeKeyHash(token);
            var cred = await repository.GetCredentialByHashAsync(keyHash, context.RequestAborted).ConfigureAwait(false);

            if (cred is null || !cred.IsActive || (cred.ExpiresAtUtc.HasValue && cred.ExpiresAtUtc.Value < DateTime.UtcNow))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync("{\"error\":\"invalid_project_credential\",\"hint\":\"the provided project credential is invalid, revoked, or expired\"}").ConfigureAwait(false);
                return;
            }

            projectCredential = cred;
        }
        else
        {
            var authenticator = context.RequestServices.GetRequiredService<GatewayAuthenticator>();
            var result = await authenticator.AuthenticateAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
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
            Credential = projectCredential,
            WorkspaceId = projectCredential is null
                ? null
                : context.Request.Headers[McpManagementCatalog.WorkspaceIdHeaderName].ToString().Trim()
        };
        CurrentStateHolder.Value = state;
        context.Items[typeof(ProjectContextMcpCredentialState).FullName!] = state;
        context.Items["ProjectContext.Credential"] = projectCredential;

        // Local API keys have full access. Project-scoped credentials are restricted by the
        // MCP protocol filters registered from GatewayHost.
        await next().ConfigureAwait(false);
    }
}
