using System.Text;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server;

internal static class SystemOneEndpoints
{
    internal static void MapSystemOneEndpoints(this IEndpointRouteBuilder endpoints)
        => endpoints.MapPost("/v1/systemone", ExecuteAsync);

    private static async Task<IResult> ExecuteAsync(HttpContext context, GatewayAuthenticator authenticator, SystemOneDecisionService service)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
            return Results.Empty;

        string json;
        try
        {
            json = await RequestBodyReader.ReadUtf8Async(context.Request, SystemOneDecisionService.MaximumRequestBytes,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (RequestBodyTooLargeException) { return Error(413, "request_body_too_large", "The System One request exceeds the size limit."); }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        { return Error(StatusCodes.Status413PayloadTooLarge, "request_body_too_large", "The System One request exceeds the size limit."); }
        catch (UnsupportedRequestBodyEncodingException) { return Error(415, "unsupported_content_encoding", "Unsupported request encoding."); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            return Results.Empty;
        }
        catch (DecoderFallbackException)
        {
            return Error(400, "systemone_invalid_request", "The request body must contain valid UTF-8 JSON.");
        }

        try
        {
            var model = BailianSystemOneProtocol.ReadModel(json);
            _ = BailianSystemOneProtocol.BuildRequest(json, model);
        }
        catch (JsonException)
        {
            return Error(400, "systemone_invalid_request", "Expected a valid System One JSON request.");
        }
        catch (ArgumentException exception) when (exception.ParamName == "questions")
        {
            return Error(StatusCodes.Status422UnprocessableEntity, "decision_question_type_unsupported",
                "The System One request contains an unsupported question type.", exception.ParamName);
        }
        catch (ArgumentException exception)
        {
            return Error(400, "systemone_invalid_request", "Expected model, state, and supported System One questions.", exception.ParamName);
        }

        try
        {
            var result = await service.ExecutePublicAsync(json, Guid.NewGuid().ToString("N"), context.RequestAborted).ConfigureAwait(false);
            if (result.StatusCode == StatusCodes.Status499ClientClosedRequest && context.RequestAborted.IsCancellationRequested)
                return Results.Empty;
            return result.IsSuccess
                ? Results.Content(result.Body!, "application/json", statusCode: result.StatusCode)
                : Error(result.StatusCode, result.ErrorCode!, "System One could not complete the request.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            return Results.Empty;
        }
        catch (Exception)
        {
            return Error(StatusCodes.Status500InternalServerError, "gateway_internal_error", "The gateway could not complete the request.");
        }
    }

    private static IResult Error(int statusCode, string code, string message, string? parameter = null) =>
        Results.Json(OpenAiApiErrorResponse.Create(message, code, param: parameter), statusCode: statusCode);
}
