using LLMGateway.Core;

namespace LLMGateway.Server.Media.Compatible;

internal static class CompatibleMediaEndpoints
{
    private const string ImagesRoute = "/v1/images/generations";
    private const string SpeechRoute = "/v1/audio/speech";
    private const string TranscriptionsRoute = "/v1/audio/transcriptions";
    private static readonly SemaphoreSlim ActiveUploads = new(4, 4);

    internal static bool IsCompatibleMediaPath(PathString path)
        => path.StartsWithSegments(ImagesRoute) || path.StartsWithSegments(SpeechRoute) || path.StartsWithSegments(TranscriptionsRoute);

    internal static void MapCompatibleMediaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(ImagesRoute, static (HttpContext context, GatewayAuthenticator auth, CompatibleMediaService service)
            => ExecuteAsync(context, auth, service, ModelType.ImageGeneration));
        endpoints.MapPost(SpeechRoute, static (HttpContext context, GatewayAuthenticator auth, CompatibleMediaService service)
            => ExecuteAsync(context, auth, service, ModelType.SpeechSynthesis));
        endpoints.MapPost(TranscriptionsRoute, static (HttpContext context, GatewayAuthenticator auth, CompatibleMediaService service)
            => ExecuteAsync(context, auth, service, ModelType.SpeechRecognition));
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, GatewayAuthenticator auth,
        CompatibleMediaService service, ModelType type)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, auth).ConfigureAwait(false))
                return Results.Empty;
            if (!ActiveUploads.Wait(0)) return Error(429, "media_capacity_exceeded");
            try
            {
                var result = await service.ExecuteAsync(context.Request, type, GatewayAuthenticationPartitionAccessor.Get(context),
                    context.RequestAborted).ConfigureAwait(false);
                if (result.Status == 499 && context.RequestAborted.IsCancellationRequested) return Results.Empty;
                if (result.Error is not null || result.Body is null)
                    return Error(result.Status, result.Error ?? "media_response_invalid");
                await Results.Bytes(result.Body, result.ContentType).ExecuteAsync(context).ConfigureAwait(false);
                return Results.Empty;
            }
            finally { ActiveUploads.Release(); }
        }
        catch (RequestBodyTooLargeException) { return Error(413, "request_body_too_large"); }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        { return Error(413, "request_body_too_large"); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        catch (Exception) { return context.Response.HasStarted ? Results.Empty : Error(500, "media_internal_error"); }
    }

    private static IResult Error(int status, string code)
        => Results.Json(OpenAiApiErrorResponse.Create("The media request could not be completed.", code), statusCode: status);
}
