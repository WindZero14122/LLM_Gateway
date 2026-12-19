using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.Media;

internal static class BailianVideoGenerationEndpoints
{
    internal const string Route = "/v1/media/videos";
    internal const string StatusRoute = Route + "/status";

    internal static void MapBailianVideoGenerationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Route, static (HttpContext context, GatewayAuthenticator authenticator, BailianVideoGenerationService service)
            => HandleAsync(context, authenticator, service, query: false));
        endpoints.MapPost(StatusRoute, static (HttpContext context, GatewayAuthenticator authenticator, BailianVideoGenerationService service)
            => HandleAsync(context, authenticator, service, query: true));
    }

    private static async Task<IResult> HandleAsync(HttpContext context, GatewayAuthenticator authenticator,
        BailianVideoGenerationService service, bool query)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
            return Results.Empty;
        context.Response.Headers.CacheControl = "no-store";
        if (GatewayAuthenticationPartitionAccessor.Get(context) is not { } owner)
            return Error(401, "local_api_key_required", "A Bearer Local API Key is required.");
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContentEncoding.Count != 0)
            return Error(415, "video_generation_json_required", "Send uncompressed application/json.");
        var admission = query ? service.Queries : service.Submissions;
        if (!admission.Wait(0)) return Error(429, "video_generation_busy", "Try again later.");

        try
        {
            var raw = await RequestBodyReader.ReadUtf8PayloadAsync(context.Request, query ? 1024 : 16 * 1024,
                context.RequestAborted).ConfigureAwait(false);
            using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
            var body = document.RootElement;
            if (body.ValueKind != JsonValueKind.Object) return Invalid();
            var properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in body.EnumerateObject())
                if (!properties.Add(p.Name) || (query ? p.Name != "job_id"
                    : p.Name is not ("provider_id" or "provider_model_id" or "prompt" or "aspect_ratio" or "allow_cloud_processing")))
                    return Invalid();

            VideoGenerationResult result;
            if (query)
            {
                if (ReadString(body, "job_id") is not { Length: 32 } id || !Guid.TryParseExact(id, "N", out var job))
                    return Invalid();
                result = await service.PollAsync(owner.Key, job.ToString("N"), context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                if (!body.TryGetProperty("allow_cloud_processing", out var consent) || consent.ValueKind != JsonValueKind.True)
                    return Error(422, "video_generation_cloud_consent_required", "Explicit permission to send this prompt to Bailian is required.");
                if (!BailianNativeModelResolver.TryReadOptionalProviderModelId(body, out var providerModelId))
                    return Invalid();
                var providerId = ReadString(body, "provider_id");
                var prompt = ReadString(body, "prompt");
                var ratio = properties.Contains("aspect_ratio") ? ReadString(body, "aspect_ratio") : "16:9";
                if (providerId is not { Length: > 0 and <= 96 } || string.IsNullOrWhiteSpace(providerId) ||
                    providerId.Any(char.IsControl) || prompt is not { Length: > 0 and <= 2000 } ||
                    string.IsNullOrWhiteSpace(prompt) ||
                    prompt.Any(static c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) ||
                    ratio is not ("16:9" or "9:16" or "1:1"))
                    return Invalid();
                result = await service.SubmitAsync(owner.Key, providerId, prompt, ratio, context.RequestAborted, providerModelId).ConfigureAwait(false);
            }

            if (result.Status == 499 && context.RequestAborted.IsCancellationRequested) return Results.Empty;
            if (result.Error == "video_generation_query_too_soon")
                context.Response.Headers.RetryAfter = "3";
            return result.Status switch
            {
                202 => Results.Json(new
                {
                    job_id = result.JobId, status = result.State,
                    model = BailianMediaProvider.VideoGenerationModel, billing = "token_plan_credits",
                    poll_after_seconds = 3
                }, statusCode: 202),
                200 => Results.Json(new
                {
                    job_id = result.JobId, status = result.State, video_url = result.VideoUrl,
                    usage = new { output_video_duration = result.DurationSeconds, fps = result.Fps },
                    poll_after_seconds = result.State is "pending" or "running" ? 3 : (int?)null
                }),
                _ => Error(result.Status, result.Error!, "Bailian video generation could not complete.")
            };
        }
        catch (RequestBodyTooLargeException)
        {
            return Error(413, "video_generation_request_too_large", "The request exceeds the size limit.");
        }
        catch (BadHttpRequestException e) when (e.StatusCode == 413)
        {
            return Error(413, "video_generation_request_too_large", "The request exceeds the size limit.");
        }
        catch (JsonException) { return Invalid(); }
        catch (FormatException) { return Invalid(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Error(504, "bailian_video_generation_timeout", "Bailian video generation request timed out.");
        }
        finally
        {
            admission.Release();
        }
    }

    private static string? ReadString(JsonElement source, string name)
        => source.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static IResult Invalid() => Error(400, "video_generation_invalid_request", "Invalid request properties.");
    private static IResult Error(int status, string code, string message)
        => Results.Json(OpenAiApiErrorResponse.Create(message, code), statusCode: status);
}
