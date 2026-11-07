using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Server.Mcp;

public static class ProjectContextMcpAccessFilter
{
    private static readonly AsyncLocal<ContextCredential?> CurrentCredentialHolder = new();

    public static ContextCredential? CurrentCredential
    {
        get => CurrentCredentialHolder.Value;
        set => CurrentCredentialHolder.Value = value;
    }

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
            await context.Response.WriteAsync("{\"error\":\"mcp_disabled\",\"hint\":\"enable MCP Server in the model selector page\"}").ConfigureAwait(false);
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

        CurrentCredentialHolder.Value = projectCredential;
        context.Items["ProjectContext.Credential"] = projectCredential;

        if (projectCredential is null)
        {
            // Master Local API Key: full access, execute normally.
            await next().ConfigureAwait(false);
            return;
        }

        // Project-scoped credential: filter tool execution and tool discovery.
        if (HttpMethods.IsPost(context.Request.Method))
        {
            context.Request.EnableBuffering();
            using var reader = new System.IO.StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
            var body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            context.Request.Body.Position = 0;

            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;

                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("method", out var methodProp))
                        {
                            var method = methodProp.GetString();
                            if (string.Equals(method, "tools/call", StringComparison.Ordinal))
                            {
                                if (root.TryGetProperty("params", out var paramsProp) &&
                                    paramsProp.TryGetProperty("name", out var nameProp))
                                {
                                    var toolName = nameProp.GetString() ?? string.Empty;
                                    if (!ProjectContextMcpConstants.AllToolNames.Contains(toolName))
                                    {
                                        var idVal = root.TryGetProperty("id", out var idProp) ? idProp.GetRawText() : "null";
                                        context.Response.StatusCode = StatusCodes.Status200OK;
                                        context.Response.ContentType = "application/json; charset=utf-8";
                                        var errJson = $"{{\"jsonrpc\":\"2.0\",\"id\":{idVal},\"error\":{{\"code\":-32601,\"message\":\"Tool '{toolName}' is not accessible with project-scoped credentials.\"}}}}";
                                        await context.Response.WriteAsync(errJson).ConfigureAwait(false);
                                        return;
                                    }
                                }
                            }
                            else if (string.Equals(method, "tools/list", StringComparison.Ordinal))
                            {
                                await InterceptAndFilterToolsListAsync(context, next).ConfigureAwait(false);
                                return;
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // If JSON is malformed, let the downstream MCP protocol parser handle it
                }
            }
        }

        await next().ConfigureAwait(false);
    }

    private static async Task InterceptAndFilterToolsListAsync(HttpContext context, Func<Task> next)
    {
        var originalBodyStream = context.Response.Body;
        await using var memStream = new System.IO.MemoryStream();
        context.Response.Body = memStream;

        try
        {
            await next().ConfigureAwait(false);
            memStream.Position = 0;

            if (context.Response.StatusCode == StatusCodes.Status200OK &&
                (context.Response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                using var responseDoc = await JsonDocument.ParseAsync(memStream, cancellationToken: context.RequestAborted).ConfigureAwait(false);
                var rootNode = JsonNode.Parse(responseDoc.RootElement.GetRawText());

                if (rootNode is JsonObject jsonObj &&
                    jsonObj["result"] is JsonObject resultObj &&
                    resultObj["tools"] is JsonArray toolsArray)
                {
                    var filteredTools = new JsonArray();
                    foreach (var tool in toolsArray)
                    {
                        if (tool is JsonObject toolObj &&
                            toolObj["name"]?.GetValue<string>() is { } toolName &&
                            ProjectContextMcpConstants.AllToolNames.Contains(toolName))
                        {
                            filteredTools.Add(tool.DeepClone());
                        }
                    }

                    resultObj["tools"] = filteredTools;
                    var modifiedBytes = Encoding.UTF8.GetBytes(rootNode.ToJsonString());
                    context.Response.Body = originalBodyStream;
                    context.Response.ContentLength = modifiedBytes.Length;
                    await originalBodyStream.WriteAsync(modifiedBytes, context.RequestAborted).ConfigureAwait(false);
                    return;
                }
            }

            memStream.Position = 0;
            context.Response.Body = originalBodyStream;
            await memStream.CopyToAsync(originalBodyStream, context.RequestAborted).ConfigureAwait(false);
        }
        catch
        {
            memStream.Position = 0;
            context.Response.Body = originalBodyStream;
            await memStream.CopyToAsync(originalBodyStream, context.RequestAborted).ConfigureAwait(false);
        }
    }
}