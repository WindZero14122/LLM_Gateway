using LLMGateway.Core;

namespace LLMGateway.Server.Media.Compatible;

internal sealed record CompatibleVideoResult(int Status, string? Error = null, byte[]? Body = null,
    string ContentType = "application/json") : ICompatibleMediaOutcome;

internal static class CompatibleVideoEndpoints
{
    internal const string Route = "/v1/videos";
    private static readonly SemaphoreSlim Downloads = new(2, 2);

    internal static void MapCompatibleVideoEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Route, static (HttpContext context, GatewayAuthenticator auth, CompatibleVideoService service)
            => ExecuteAsync(context, auth, (partition, cancellationToken) =>
                service.SubmitVideoAsync(context.Request, partition, cancellationToken)));
        endpoints.MapGet(Route + "/{id}", static (HttpContext context, string id, GatewayAuthenticator auth, CompatibleVideoService service)
            => ExecuteAsync(context, auth, (partition, cancellationToken) =>
                service.GetVideoAsync(id, content: false, partition, cancellationToken)));
        endpoints.MapGet(Route + "/{id}/content", static (HttpContext context, string id, GatewayAuthenticator auth, CompatibleVideoService service)
            => ExecuteAsync(context, auth, (partition, cancellationToken) =>
                service.GetVideoAsync(id, content: true, partition, cancellationToken), limitedDownload: true));
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, GatewayAuthenticator auth,
        Func<GatewayAuthenticationPartition, CancellationToken, Task<CompatibleVideoResult>> execute, bool limitedDownload = false)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, auth).ConfigureAwait(false))
                return Results.Empty;
            if (GatewayAuthenticationPartitionAccessor.Get(context) is not { IsLocalApiKey: true } partition)
                return Error(403, "video_access_denied");
            if (context.Request.QueryString.HasValue || context.Request.Headers.ContainsKey("Range"))
                return Error(400, "video_request_options_unsupported");
            if (limitedDownload && !Downloads.Wait(0)) return Error(429, "video_download_busy");
            try
            {
                var result = await execute(partition, context.RequestAborted).ConfigureAwait(false);
                if (result.Status == 499 && context.RequestAborted.IsCancellationRequested) return Results.Empty;
                if (result.Error is not null) return Error(result.Status, result.Error);
                if (result.Body is null) return Error(502, "video_response_invalid");
                context.Response.StatusCode = result.Status;
                await Results.Bytes(result.Body, result.ContentType).ExecuteAsync(context).ConfigureAwait(false);
                return Results.Empty;
            }
            finally { if (limitedDownload) Downloads.Release(); }
        }
        catch (RequestBodyTooLargeException) { return Error(413, "request_body_too_large"); }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        { return Error(413, "request_body_too_large"); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        catch (Exception) { return context.Response.HasStarted ? Results.Empty : Error(500, "video_internal_error"); }
    }

    private static IResult Error(int status, string code)
        => Results.Json(OpenAiApiErrorResponse.Create("The video request could not be completed.", code), statusCode: status);
}
