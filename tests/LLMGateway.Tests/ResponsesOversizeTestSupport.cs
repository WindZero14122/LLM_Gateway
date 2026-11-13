using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

/// <summary>
/// Drives the Responses endpoint in-process so a request can declare a
/// Content-Length far larger than its body. HttpClient refuses to send that
/// mismatch before the request leaves, but the gateway still has to reject it,
/// and the pre-check throws without ever reading the body, so no 20 MiB buffer
/// is allocated.
/// </summary>
internal static class ResponsesOversizeTestSupport
{
    public static async Task<(int StatusCode, JsonElement Error)> SendOversizedAsync(
        IServiceProvider services,
        string authorization,
        string? accountHeader,
        long declaredContentLength)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Headers.Authorization = authorization;
        if (accountHeader is not null)
        {
            context.Request.Headers["chatgpt-account-id"] = accountHeader;
        }

        context.Request.ContentLength = declaredContentLength;
        context.Request.Body = Stream.Null;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;

        await ResponsesEndpoint.HandleAsync(
            context,
            services.GetRequiredService<GatewayAuthenticator>(),
            services.GetRequiredService<GatewayRuntimeConfiguration>(),
            services.GetRequiredService<GatewayCatalog>(),
            services.GetRequiredService<IHttpClientFactory>(),
            new InMemoryUsageLedger(),
            services.GetRequiredService<ILoggerFactory>(),
            services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            services.GetRequiredService<ICodexResponsesExecutor>(),
            new CodexAccountResolver(services.GetRequiredService<IOAuthCredentialRepository>()),
            services.GetRequiredService<AntigravityResponsesAdapter>());

        responseBody.Position = 0;
        using var document = await JsonDocument.ParseAsync(responseBody);
        return (context.Response.StatusCode, document.RootElement.GetProperty("error").Clone());
    }
}