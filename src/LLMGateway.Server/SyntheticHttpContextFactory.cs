using System.Text;

namespace LLMGateway.Server;

/// <summary>
/// Builds isolated <see cref="DefaultHttpContext"/> instances for internal
/// cross-protocol translation and race candidate dispatch without sharing
/// mutable response or header state.
/// </summary>
internal static class SyntheticHttpContextFactory
{
    internal static readonly string[] SessionHeaders =
    [
        "x-opencode-client",
        "x-opencode-project",
        "x-opencode-session",
        "x-opencode-request",
        "x-session-affinity",
        "x-session-id",
        "x-conversation-id"
    ];

    public static DefaultHttpContext CreateJsonPost(
        IServiceProvider? services,
        CancellationToken requestAborted,
        string traceIdentifier,
        GatewayAuthenticationPartition? caller = null,
        string? jsonBody = null,
        Stream? responseBody = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services!,
            RequestAborted = requestAborted,
            TraceIdentifier = traceIdentifier
        };
        GatewayAuthenticationPartitionAccessor.Set(context, caller);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        if (jsonBody is not null)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
            context.Request.ContentLength = bodyBytes.Length;
            context.Request.Body = new MemoryStream(bodyBytes, writable: false);
        }

        if (responseBody is not null)
        {
            context.Response.Body = responseBody;
        }

        return context;
    }

    public static DefaultHttpContext CreateForwardedChatContext(
        HttpContext source,
        string chatJson,
        bool includeApiKey = false)
    {
        var context = CreateJsonPost(
            source.RequestServices,
            source.RequestAborted,
            source.TraceIdentifier,
            GatewayAuthenticationPartitionAccessor.Get(source),
            jsonBody: chatJson);
        context.Request.Headers.Authorization = source.Request.Headers.Authorization;
        if (includeApiKey)
        {
            context.Request.Headers["x-api-key"] = source.Request.Headers["x-api-key"];
        }

        CopyHeaders(source.Request.Headers, context, SessionHeaders);
        return context;
    }

    public static void CopyHeaders(
        IHeaderDictionary source,
        HttpContext target,
        IEnumerable<string> headerNames)
    {
        foreach (var headerName in headerNames)
        {
            if (source.TryGetValue(headerName, out var value))
            {
                target.Request.Headers[headerName] = value;
            }
        }
    }
}
