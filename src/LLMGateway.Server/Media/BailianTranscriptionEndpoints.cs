using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.Media;

internal static class BailianTranscriptionEndpoints
{
    internal const string Route = "/v1/media/transcriptions";

    internal static void MapBailianTranscriptionEndpoints(this IEndpointRouteBuilder endpoints)
        => endpoints.MapPost(Route, TranscribeAsync);

    private static async Task<IResult> TranscribeAsync(
        HttpContext context, GatewayAuthenticator authenticator, BailianTranscriptionService service)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
            return Results.Empty;
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContentEncoding.Count != 0)
            return Error(415, "transcription_json_required", "Send uncompressed application/json.");
        if (!service.Admission.Wait(0))
            return Error(429, "transcription_busy", "The transcription queue is full.");

        try
        {
            var raw = await RequestBodyReader.ReadUtf8PayloadAsync(context.Request,
                BailianWaveInput.MaximumBase64Length + 2048, context.RequestAborted).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
            var body = doc.RootElement;
            if (body.ValueKind != JsonValueKind.Object)
                return Error(400, "transcription_invalid_request", "Expected a JSON object.");
            var properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in body.EnumerateObject())
                if (!properties.Add(p.Name) || p.Name is not ("provider_id" or "provider_model_id" or "audio_wav_base64" or "allow_cloud_processing"))
                    return Error(400, "transcription_invalid_request", "An unsupported or duplicate property was supplied.");
            if (!body.TryGetProperty("allow_cloud_processing", out var consent) || consent.ValueKind != JsonValueKind.True)
                return Error(422, "transcription_cloud_consent_required", "Explicit permission to send this audio to Bailian is required.");
            if (!body.TryGetProperty("provider_id", out var provider) || provider.ValueKind != JsonValueKind.String ||
                provider.GetString() is not { Length: > 0 and <= 96 } providerId ||
                !body.TryGetProperty("audio_wav_base64", out var audio) || audio.ValueKind != JsonValueKind.String ||
                audio.GetString() is not { Length: > 0 and <= BailianWaveInput.MaximumBase64Length } base64)
                return Error(400, "transcription_invalid_request", "A configured provider ID and base64 WAV are required.");

            if (!BailianNativeModelResolver.TryReadOptionalProviderModelId(body, out var providerModelId))
                return Error(400, "transcription_invalid_request", "provider_model_id must be a bounded non-empty string.");
            var wave = Convert.FromBase64String(base64);
            var duration = BailianWaveInput.ReadDurationMilliseconds(wave);
            var result = await service.TranscribeAsync(providerId, wave, duration, context.RequestAborted, providerModelId).ConfigureAwait(false);
            if (result.Status == 499 && context.RequestAborted.IsCancellationRequested) return Results.Empty;
            return result.Status == 200
                ? Results.Json(new
                {
                    model = BailianMediaProvider.TranscriptionModel,
                    billing = "token_plan_credits",
                    text = result.Text,
                    time_basis = "source",
                    duration_ms = duration,
                    words = result.Words
                })
                : Error(result.Status, result.Error!, "Bailian transcription could not complete.");
        }
        catch (RequestBodyTooLargeException)
        {
            return Error(413, "transcription_request_too_large", "The audio exceeds the size limit.");
        }
        catch (BadHttpRequestException e) when (e.StatusCode == 413)
        {
            return Error(413, "transcription_request_too_large", "The audio exceeds the size limit.");
        }
        catch (JsonException)
        {
            return Error(400, "transcription_invalid_request", "Expected valid JSON.");
        }
        catch (FormatException)
        {
            return Error(400, "transcription_invalid_wav", "Expected mono PCM WAV, 16 kHz, 16-bit, up to 5 minutes.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Error(504, "bailian_transcription_timeout", "Bailian transcription timed out.");
        }
        finally
        {
            service.Admission.Release();
        }
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(OpenAiApiErrorResponse.Create(message, code), statusCode: status);
}
