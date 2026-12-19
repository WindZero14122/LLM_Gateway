using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.Media;

internal static class BailianImageGenerationEndpoints
{
    internal const string Route = "/v1/media/images";

    internal static void MapBailianImageGenerationEndpoints(this IEndpointRouteBuilder endpoints)
        => endpoints.MapPost(Route, GenerateAsync);

    private static async Task<IResult> GenerateAsync(
        HttpContext context, GatewayAuthenticator authenticator, BailianImageGenerationService service)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
            return Results.Empty;
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContentEncoding.Count != 0)
            return Error(415, "image_generation_json_required", "Send uncompressed application/json.");
        if (!service.Admission.Wait(0))
            return Error(429, "image_generation_busy", "The image generation queue is full.");

        try
        {
            var raw = await RequestBodyReader.ReadUtf8PayloadAsync(context.Request, 16 * 1024, context.RequestAborted)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
            var body = doc.RootElement;
            if (body.ValueKind != JsonValueKind.Object) return Invalid();
            var properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in body.EnumerateObject())
                if (!properties.Add(property.Name) ||
                    property.Name is not ("provider_id" or "provider_model_id" or "prompt" or "aspect_ratio" or "allow_cloud_processing"))
                    return Invalid();
            if (!body.TryGetProperty("allow_cloud_processing", out var consent) || consent.ValueKind != JsonValueKind.True)
                return Error(422, "image_generation_cloud_consent_required", "Explicit permission to send this prompt to Bailian is required.");

            if (!BailianNativeModelResolver.TryReadOptionalProviderModelId(body, out var providerModelId))
                return Invalid();
            var providerId = ReadString(body, "provider_id");
            var prompt = ReadString(body, "prompt");
            var ratio = properties.Contains("aspect_ratio") ? ReadString(body, "aspect_ratio") : "1:1";
            var size = ratio switch
            {
                "1:1" => "1024*1024",
                "16:9" => "1280*720",
                "9:16" => "720*1280",
                _ => null
            };
            if (providerId is not { Length: > 0 and <= 96 } || string.IsNullOrWhiteSpace(providerId) ||
                providerId.Any(char.IsControl) || prompt is not { Length: > 0 and <= 2000 } ||
                string.IsNullOrWhiteSpace(prompt) ||
                prompt.Any(static c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) || size is null)
                return Invalid();

            var result = await service.GenerateAsync(providerId, prompt, size, context.RequestAborted, providerModelId).ConfigureAwait(false);
            if (result.Status == 499 && context.RequestAborted.IsCancellationRequested) return Results.Empty;
            return result.Status == 200
                ? Results.Json(new
                {
                    model = BailianMediaProvider.ImageGenerationModel,
                    billing = "token_plan_credits",
                    aspect_ratio = ratio,
                    image_url = result.ImageUrl,
                    usage = new { image_count = result.ImageCount, width = result.Width, height = result.Height }
                })
                : Error(result.Status, result.Error!, "Bailian image generation could not complete.");
        }
        catch (RequestBodyTooLargeException)
        {
            return Error(413, "image_generation_request_too_large", "The request exceeds the size limit.");
        }
        catch (BadHttpRequestException e) when (e.StatusCode == 413)
        {
            return Error(413, "image_generation_request_too_large", "The request exceeds the size limit.");
        }
        catch (JsonException) { return Invalid(); }
        catch (FormatException) { return Invalid(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Error(504, "bailian_image_generation_timeout", "Bailian image generation timed out.");
        }
        finally
        {
            service.Admission.Release();
        }
    }

    private static string? ReadString(JsonElement source, string name)
        => source.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static IResult Invalid() => Error(400, "image_generation_invalid_request",
        "Send provider_id, prompt (up to 2000 characters), and optionally aspect_ratio (1:1, 16:9 or 9:16).");

    private static IResult Error(int status, string code, string message)
        => Results.Json(OpenAiApiErrorResponse.Create(message, code), statusCode: status);
}
