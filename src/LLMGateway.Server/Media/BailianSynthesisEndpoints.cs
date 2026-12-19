using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.Media;

internal static class BailianSynthesisEndpoints
{
    internal const string Route = "/v1/media/speech";

    internal static void MapBailianSynthesisEndpoints(this IEndpointRouteBuilder endpoints)
        => endpoints.MapPost(Route, SynthesizeAsync);

    private static async Task<IResult> SynthesizeAsync(
        HttpContext context, GatewayAuthenticator authenticator, BailianSynthesisService service)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
            return Results.Empty;
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContentEncoding.Count != 0)
            return Error(415, "speech_json_required", "Send uncompressed application/json.");
        if (!service.Admission.Wait(0))
            return Error(429, "speech_busy", "The synthesis queue is full.");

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
                    property.Name is not ("provider_id" or "provider_model_id" or "text" or "voice" or "format" or "allow_cloud_processing"))
                    return Invalid();
            if (!body.TryGetProperty("allow_cloud_processing", out var consent) || consent.ValueKind != JsonValueKind.True)
                return Error(422, "speech_cloud_consent_required", "Explicit permission to send this text to Bailian is required.");

            if (!BailianNativeModelResolver.TryReadOptionalProviderModelId(body, out var providerModelId))
                return Invalid();
            var providerId = ReadString(body, "provider_id");
            var text = ReadString(body, "text");
            var voice = ReadString(body, "voice");
            var format = body.TryGetProperty("format", out var formatValue) && formatValue.ValueKind == JsonValueKind.String
                ? formatValue.GetString() : properties.Contains("format") ? null : "wav";
            if (providerId is not { Length: > 0 and <= 96 } || string.IsNullOrWhiteSpace(providerId) ||
                providerId.Any(char.IsControl) || text is not { Length: > 0 and <= 2000 } || string.IsNullOrWhiteSpace(text) ||
                text.Any(static c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) ||
                voice is not { Length: > 0 and <= 128 } ||
                voice.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
                format is not ("wav" or "mp3"))
                return Invalid();

            var result = await service.SynthesizeAsync(providerId, text, voice, format, context.RequestAborted, providerModelId).ConfigureAwait(false);
            if (result.Status == 499 && context.RequestAborted.IsCancellationRequested) return Results.Empty;
            return result.Status == 200
                ? Results.Json(new
                {
                    model = BailianMediaProvider.SynthesisModel,
                    billing = "token_plan_credits",
                    format,
                    sample_rate = 22050,
                    audio_url = result.AudioUrl,
                    expires_at = result.ExpiresAt,
                    usage = new { characters = result.Characters }
                })
                : Error(result.Status, result.Error!, "Bailian synthesis could not complete.");
        }
        catch (RequestBodyTooLargeException)
        {
            return Error(413, "speech_request_too_large", "The request exceeds the size limit.");
        }
        catch (BadHttpRequestException e) when (e.StatusCode == 413)
        {
            return Error(413, "speech_request_too_large", "The request exceeds the size limit.");
        }
        catch (JsonException) { return Invalid(); }
        catch (FormatException) { return Invalid(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Error(504, "bailian_synthesis_timeout", "Bailian synthesis timed out.");
        }
        finally
        {
            service.Admission.Release();
        }
    }

    private static string? ReadString(JsonElement source, string name)
        => source.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static IResult Invalid() => Error(400, "speech_invalid_request",
        "Send provider_id, text (up to 2000 characters), voice, and optionally format (wav or mp3).");

    private static IResult Error(int status, string code, string message)
        => Results.Json(OpenAiApiErrorResponse.Create(message, code), statusCode: status);
}
