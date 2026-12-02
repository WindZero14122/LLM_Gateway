using System.Text.Json;

namespace LLMGateway.Server;

internal static class SystemOneEndpoints
{
    internal static void MapSystemOneEndpoints(this IEndpointRouteBuilder endpoints)
        => endpoints.MapPost("/v1/systemone", ExecuteAsync);

    private static async Task<IResult> ExecuteAsync(HttpContext context, GatewayAuthenticator authenticator, SystemOneDecisionService service)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
            return Results.Empty;

        try
        {
            var json = await RequestBodyReader.ReadUtf8Async(context.Request, SystemOneDecisionService.MaximumRequestBytes,
                context.RequestAborted).ConfigureAwait(false);
            var result = await service.ExecutePublicAsync(json, Guid.NewGuid().ToString("N"), context.RequestAborted).ConfigureAwait(false);
            return result.IsSuccess
                ? Results.Content(result.Body!, "application/json", statusCode: result.StatusCode)
                : Error(result.StatusCode, result.ErrorCode!, "System One could not complete the request.");
        }
        catch (RequestBodyTooLargeException) { return Error(413, "request_body_too_large", "The System One request exceeds the size limit."); }
        catch (UnsupportedRequestBodyEncodingException) { return Error(415, "unsupported_content_encoding", "Unsupported request encoding."); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException)
        {
            var parameter = (exception as ArgumentException)?.ParamName;
            return Error(400, "systemone_invalid_request", "Expected model, state, and supported System One questions.", parameter);
        }
    }

    private static IResult Error(int statusCode, string code, string message, string? parameter = null) =>
        Results.Json(OpenAiApiErrorResponse.Create(message, code, param: parameter), statusCode: statusCode);
}
