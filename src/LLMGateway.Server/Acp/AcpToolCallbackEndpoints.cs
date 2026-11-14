using System.Text.Json;
using LLMGateway.Server.Acp;

namespace LLMGateway.Server;

/// <summary>Private loopback callback used only by an ACP stdio MCP bridge.</summary>
public static class AcpToolCallbackEndpoints
{
    public const string Route = "/internal/acp/tool-call";
    private const long MaxRequestBodyBytes = 2 * 1024 * 1024;
    private const int WaitTimeoutSeconds = 120;

    public static IEndpointRouteBuilder MapAcpToolCallbackEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Route, (HttpContext context, AcpPendingStore pending, CancellationToken cancellationToken) => HandleAsync(context, pending, cancellationToken));
        return endpoints;
    }

    private static Task HandleAsync(HttpContext context, AcpPendingStore pending, CancellationToken cancellationToken)
        => HandleAsync(context, pending, TimeSpan.FromSeconds(WaitTimeoutSeconds), cancellationToken);

    internal static async Task HandleAsync(HttpContext context, AcpPendingStore pending, TimeSpan waitTimeout, CancellationToken cancellationToken)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && !System.Net.IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "acp_callback_loopback_required");
            return;
        }
        if (context.Request.ContentLength is > MaxRequestBodyBytes)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "acp_callback_too_large");
            return;
        }
        if (!context.Request.HasJsonContentType())
        {
            await WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, "acp_callback_json_required");
            return;
        }

        string body;
        try { body = await RequestBodyReader.ReadUtf8Async(context.Request, MaxRequestBodyBytes, cancellationToken); }
        catch (RequestBodyTooLargeException) { await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "acp_callback_too_large"); return; }
        catch (UnsupportedRequestBodyEncodingException) { await WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, "acp_callback_encoding_unsupported"); return; }
        catch (Exception exception) when (exception is IOException or System.Text.DecoderFallbackException or InvalidDataException) { await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "acp_callback_invalid"); return; }

        string? pendingId;
        string? toolName;
        string argumentsJson;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("pendingId", out var pendingElement) || pendingElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("toolName", out var nameElement) || nameElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            pendingId = pendingElement.GetString();
            toolName = nameElement.GetString();
            argumentsJson = arguments.GetRawText();
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "acp_callback_invalid");
            return;
        }

        if (string.IsNullOrWhiteSpace(pendingId) || string.IsNullOrWhiteSpace(toolName))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "acp_callback_invalid");
            return;
        }
        var token = context.Request.Headers["X-Acp-Bridge-Token"].ToString();
        if (token.Length is < 32 or > 1024)
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "acp_callback_unauthorized");
            return;
        }
        var invocation = pending.TryAcceptToolCall(pendingId, token, toolName, argumentsJson);
        if (invocation is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status409Conflict, "acp_callback_unavailable");
            return;
        }



        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(waitTimeout);
        AcpToolResult result;
        try { result = await invocation.Completion.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            pending.TryCancelInvocation(pendingId, invocation.Partition, invocation.CallId);
            await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout, "acp_tool_timeout");
            return;
        }
        catch (AcpPendingUnavailableException)
        {
            await WriteErrorAsync(context, StatusCodes.Status410Gone, "acp_tool_expired");
            return;
        }
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            content = new[] { new { type = "text", text = result.Text } },
            isError = result.IsError
        }), cancellationToken);
    }

    private static async Task WriteErrorAsync(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = new { code } }));
    }
}
