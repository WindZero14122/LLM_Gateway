using System.Text;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.BailianSpecial;

internal static class BailianSpecialTextEndpoints
{
    internal const string GenericEmbeddingsRoute = "/v1/embeddings";
    internal const string GenericRerankRoute = "/v1/rerank";
    internal const string BailianEmbeddingsRoute = "/compatible-mode/v1/embeddings";
    internal const string BailianReranksRoute = "/compatible-api/v1/reranks";

    internal static bool IsSpecialTextPath(PathString path)
        => path.StartsWithSegments(GenericEmbeddingsRoute) || path.StartsWithSegments(BailianEmbeddingsRoute) ||
           path.StartsWithSegments(BailianReranksRoute) || path.StartsWithSegments(GenericRerankRoute);

    internal static IEndpointRouteBuilder MapBailianSpecialTextEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(GenericEmbeddingsRoute, static (HttpContext context, GatewayAuthenticator auth, BailianSpecialTextService service)
            => ExecuteAsync(context, auth, service, ModelType.Embedding, bailianWire: false));
        endpoints.MapPost(BailianEmbeddingsRoute, static (HttpContext context, GatewayAuthenticator auth, BailianSpecialTextService service)
            => ExecuteAsync(context, auth, service, ModelType.Embedding, bailianWire: true));
        endpoints.MapPost(BailianReranksRoute, static (HttpContext context, GatewayAuthenticator auth, BailianSpecialTextService service)
            => ExecuteAsync(context, auth, service, ModelType.Rerank, bailianWire: true));
        endpoints.MapPost(GenericRerankRoute, static (HttpContext context, GatewayAuthenticator auth, BailianSpecialTextService service)
            => ExecuteAsync(context, auth, service, ModelType.Rerank, bailianWire: false));
        return endpoints;
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, GatewayAuthenticator auth,
        BailianSpecialTextService service, ModelType type, bool bailianWire)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, auth).ConfigureAwait(false))
                return Results.Empty;
            if (!context.Request.HasJsonContentType() || context.Request.Headers.ContentEncoding.Count != 0)
                return Error(415, "special_api_json_required", "Send uncompressed application/json.");
            var raw = await RequestBodyReader.ReadUtf8PayloadAsync(context.Request, BailianSpecialTextWire.MaximumRequestBytes,
                context.RequestAborted).ConfigureAwait(false);
            using var json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
            if (!BailianSpecialTextWire.TryReadRequest(json.RootElement, type, out var request) || request is null)
                return Error(400, "special_api_invalid_request", type == ModelType.Embedding
                    ? "Send a model and nonempty text input or text array; encoding_format may be float or base64."
                    : "Send a model, query and nonempty array of document strings, with optional top_n.");
            var response = await service.ExecuteAsync(request, bailianWire, GatewayAuthenticationPartitionAccessor.Get(context),
                context.RequestAborted).ConfigureAwait(false);
            if (response.Status == 499 && context.RequestAborted.IsCancellationRequested) return Results.Empty;
            return response.Status == 200 ? Results.Bytes(response.Body!, "application/json")
                : Error(response.Status, response.Error!, "The specialized model could not complete the request.");
        }
        catch (RequestBodyTooLargeException) { return Error(413, "request_body_too_large", "The request exceeds the size limit."); }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        { return Error(413, "request_body_too_large", "The request exceeds the size limit."); }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        { return Error(400, "special_api_invalid_request", "Expected valid JSON."); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        catch (Exception) { return Error(503, "special_api_unavailable", "The specialized API is temporarily unavailable."); }
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(OpenAiApiErrorResponse.Create(message, code), statusCode: status);
}
