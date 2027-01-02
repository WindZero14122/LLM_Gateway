using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Server.BailianSpecial;
using LLMGateway.Server.Media.Compatible;

namespace LLMGateway.Server.Media;

internal static class VendorNativeEndpoints
{
    private const int AudioRequestLimit = 14 * 1024 * 1024;
    private const int AudioResponseLimit = 16 * 1024 * 1024;
    private static readonly SemaphoreSlim Active = new(4, 4);
    private sealed record Reply(int Status, string? Error = null, byte[]? Body = null) : ICompatibleMediaOutcome;

    internal static void MapVendorNativeEndpoints(this IEndpointRouteBuilder app)
    {
        foreach (var protocol in VendorModelProtocols.All.Where(p => p.Protocol is not (UpstreamProtocol.BailianVideos or UpstreamProtocol.BailianCompatibleImages)))
            app.MapPost(protocol.GatewayPath, (HttpContext context, GatewayAuthenticator auth, CompatibleMediaDispatch dispatch) =>
                ExecuteAsync(context, auth, dispatch, protocol));
    }

    internal static bool IsVendorNativePath(PathString path)
        => VendorModelProtocols.All.Any(protocol => path.StartsWithSegments(protocol.GatewayPath));

    private static async Task<IResult> ExecuteAsync(HttpContext context, GatewayAuthenticator auth,
        CompatibleMediaDispatch dispatch, VendorModelProtocol protocol)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, auth).ConfigureAwait(false)) return Results.Empty;
        var request = context.Request;
        if (!request.HasJsonContentType() || request.Headers.ContentEncoding.Count != 0 || request.QueryString.HasValue)
            return Error(415, "vendor_json_required");
        if (request.Headers.ContainsKey("X-DashScope-SSE") || request.Headers.ContainsKey("X-DashScope-Async"))
            return Error(400, "vendor_async_or_stream_unsupported");
        if ((protocol.Type is ModelType.ImageGeneration or ModelType.SpeechRecognition or ModelType.SpeechSynthesis ||
             protocol.Protocol == UpstreamProtocol.BailianMultimodalEmbedding) &&
            (request.Headers[BailianNativeMediaSchema.ConsentHeader] is not { Count: 1 } consent ||
             !string.Equals(consent[0], "true", StringComparison.OrdinalIgnoreCase)))
            return Error(422, "vendor_consent_required");
        if (!Active.Wait(0)) return Error(429, "vendor_capacity_exceeded");
        try
        {
            var token = context.RequestAborted;
            var raw = await RequestBodyReader.ReadUtf8PayloadAsync(request,
                protocol.Type == ModelType.SpeechRecognition || protocol.Protocol == UpstreamProtocol.BailianMultimodalEmbedding
                    ? AudioRequestLimit : 256 * 1024, token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 12 });
            var root = json.RootElement;
            if (!TryValidateRequest(protocol.Protocol, root, out var id)) return Error(400, "vendor_request_invalid");
            var result = await dispatch.RunAsync<Reply>(id!, protocol.Type, GatewayAuthenticationPartitionAccessor.Get(context),
                token, static (status, code) => new(status, code), async session =>
                {
                    if (!TryBuildUpstreamBody(protocol.Protocol, root, session.Model.ModelId, session.Model.DefaultParameters, out var body))
                        return new(400, "vendor_request_invalid");
                    using var send = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
                    { Content = new ByteArrayContent(body) };
                    send.Content.Headers.ContentType = new("application/json");
                    using var response = await session.SendAsync(send).ConfigureAwait(false);
                    if ((int)response.StatusCode == 429) return new(429, "vendor_upstream_rate_limited");
                    if ((int)response.StatusCode != 200 || response.Content.Headers.ContentEncoding.Count > 0 ||
                        response.Content.Headers.ContentType?.MediaType != "application/json") return new(502, "vendor_upstream_rejected");
                    try
                    {
                        var maximum = protocol.Type == ModelType.SpeechSynthesis ? AudioResponseLimit : 4 * 1024 * 1024;
                        if (response.Content.Headers.ContentLength > maximum) return new(502, "vendor_response_too_large");
                        await using var source = await response.Content.ReadAsStreamAsync(session.Token).ConfigureAwait(false);
                        var bytes = await CompatibleVideoRequest.ReadBoundedAsync(source, maximum, session.Token).ConfigureAwait(false);
                        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
                        return IsValidResponse(protocol.Protocol, document.RootElement, session.Credential.ApiKey)
                            ? new(200, Body: bytes) : new(502, "vendor_response_invalid");
                    }
                    catch (BadHttpRequestException) { return new(502, "vendor_response_too_large"); }
                    catch (Exception e) when (e is JsonException or InvalidOperationException) { return new(502, "vendor_response_invalid"); }
                }, requiredProtocol: protocol.Protocol).ConfigureAwait(false);
            if (result.Status == 499 && token.IsCancellationRequested) return Results.Empty;
            if (result.Body is null) return Error(result.Status, result.Error ?? "vendor_response_invalid");
            await Results.Bytes(result.Body, "application/json").ExecuteAsync(context).ConfigureAwait(false);
            return Results.Empty;
        }
        catch (RequestBodyTooLargeException) { return Error(413, "request_body_too_large"); }
        catch (BadHttpRequestException e) when (e.StatusCode == 413) { return Error(413, "request_body_too_large"); }
        catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException)
        { return context.Response.HasStarted ? Results.Empty : Error(400, "vendor_request_invalid"); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        finally { Active.Release(); }
    }

    internal static bool TryValidateRequest(UpstreamProtocol protocol, JsonElement root, out string? model)
    {
        model = Read(root, "model");
        if (model is not { Length: > 0 and <= 128 } || model != model.Trim() || model.Any(char.IsControl) ||
            BailianNativeMediaProtocol.ContainsDuplicateFields(root)) return false;
        if (protocol is UpstreamProtocol.MiMoSpeech or UpstreamProtocol.MiMoTranscriptions)
            return MiMoRequest(protocol, root);
        if (!Only(root, "model", "input", "parameters") || Get(root, "input") is not { ValueKind: JsonValueKind.Object } input)
            return false;
        var parameters = Get(root, "parameters");
        return protocol switch
        {
            UpstreamProtocol.BailianImages => ImageRequest(input, parameters),
            UpstreamProtocol.BailianSpeech => Only(input, "text", "voice", "language_type") &&
                Text(Read(input, "text"), 600) &&
                Optional(input, "voice", value => Text(StringValue(value), 128)) &&
                Optional(input, "language_type", value => Text(StringValue(value), 40)) && parameters.ValueKind == JsonValueKind.Undefined,
            UpstreamProtocol.BailianAudio3Speech => parameters.ValueKind == JsonValueKind.Undefined &&
                Only(input, "text", "voice", "format", "sample_rate") &&
                Text(Read(input, "text"), 2000) &&
                Optional(input, "voice", value => Text(StringValue(value), 128)) &&
                Optional(input, "format", value => StringValue(value) is "mp3" or "wav") &&
                Optional(input, "sample_rate", value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var rate) && rate == 22050),
            UpstreamProtocol.BailianAudio4Speech => parameters.ValueKind == JsonValueKind.Undefined &&
                Only(input, "text", "voice", "format", "sample_rate", "speech_mode", "duration", "enable_ssml", "speaker_timbre", "speaker_prosody") &&
                Text(Read(input, "text"), 2000) &&
                Optional(input, "voice", value => Text(StringValue(value), 128)) &&
                Optional(input, "format", value => StringValue(value) is "wav" or "mp3" or "pcm") &&
                Optional(input, "sample_rate", value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var rate) && rate is 8000 or 16000 or 22050 or 24000 or 48000) &&
                Optional(input, "speech_mode", value => StringValue(value) is "prosody" or "similarity") &&
                Optional(input, "duration", value => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var sec) && double.IsFinite(sec) && sec is > 0 and <= 60) &&
                Optional(input, "enable_ssml", value => value.ValueKind is JsonValueKind.True or JsonValueKind.False) &&
                Optional(input, "speaker_timbre", value => Text(StringValue(value), 128)) &&
                Optional(input, "speaker_prosody", value => Text(StringValue(value), 128)),
            UpstreamProtocol.BailianTranscriptions => Only(input, "messages") &&
                OneUserPart(Get(input, "messages")) is { } part && Only(part, "audio") && InlineWave(Read(part, "audio")) &&
                Params(parameters, "asr_options") && AsrOptions(Get(parameters, "asr_options")),
            UpstreamProtocol.BailianAudio3Transcriptions => Only(input, "messages") &&
                OneUserPart(Get(input, "messages")) is { } audio3Part && Only(audio3Part, "type", "input_audio") &&
                Read(audio3Part, "type") == "input_audio" &&
                Get(audio3Part, "input_audio") is var audio3Input && Only(audio3Input, "data") &&
                InlineWave(Read(audio3Input, "data")) &&
                Params(parameters, "format", "sample_rate", "language_hints") &&
                Optional(parameters, "format", value => StringValue(value) == "wav") &&
                Optional(parameters, "sample_rate", value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var rate) && rate == 16000) &&
                Optional(parameters, "language_hints", value => ArrayOf(value, 4, hint =>
                    Text(StringValue(hint), 12) && StringValue(hint)!.All(static c => char.IsAsciiLetter(c) || c == '-'))),
            UpstreamProtocol.BailianAudio4Transcriptions => Only(input, "messages") &&
                OneUserPart(Get(input, "messages")) is { } audio4Part && Only(audio4Part, "type", "input_audio") &&
                Read(audio4Part, "type") == "input_audio" &&
                Get(audio4Part, "input_audio") is var audio4Input && Only(audio4Input, "data") &&
                InlineWave(Read(audio4Input, "data")) &&
                Params(parameters, "format", "sample_rate", "language", "language_hints", "enable_itn", "enable_diarization") &&
                Optional(parameters, "format", value => StringValue(value) == "wav") &&
                Optional(parameters, "sample_rate", value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var rate) && rate == 16000) &&
                Optional(parameters, "language", value => Text(StringValue(value), 24)) &&
                Optional(parameters, "language_hints", value => ArrayOf(value, 4, hint =>
                    Text(StringValue(hint), 12) && StringValue(hint)!.All(static c => char.IsAsciiLetter(c) || c == '-'))) &&
                Optional(parameters, "enable_itn", value => value.ValueKind is JsonValueKind.True or JsonValueKind.False) &&
                Optional(parameters, "enable_diarization", value => value.ValueKind is JsonValueKind.True or JsonValueKind.False),
            UpstreamProtocol.BailianTextEmbedding => Only(input, "texts") && TextArray(Get(input, "texts"), 25, 32768) &&
                ScalarParams(parameters, "text_type", "dimension", "output_type", "instruct"),
            UpstreamProtocol.BailianMultimodalEmbedding => Only(input, "contents") &&
                ArrayOf(Get(input, "contents"), 16, MultimodalPart) &&
                ScalarParams(parameters, "dimension", "enable_fusion", "res_level", "max_video_frames", "instruct"),
            UpstreamProtocol.BailianRerank => Only(input, "query", "documents") &&
                Text(Read(input, "query"), 16384) && TextArray(Get(input, "documents"), 100, 16384) &&
                ScalarParams(parameters, "top_n", "return_documents", "instruct"),
            _ => false
        };
    }

    private static bool ImageRequest(JsonElement input, JsonElement parameters)
        => Only(input, "messages") && OneUserPart(Get(input, "messages")) is { } part && Only(part, "text") &&
           Text(Read(part, "text"), 4000) && ScalarParams(parameters, "size", "n", "watermark", "prompt_extend", "seed", "negative_prompt", "response_format") &&
           Optional(parameters, "response_format", value => StringValue(value) == "url");

    private static bool MiMoRequest(UpstreamProtocol protocol, JsonElement root)
    {
        var messages = Get(root, "messages");
        if (!Optional(root, "stream", value => value.ValueKind == JsonValueKind.False)) return false;
        if (protocol == UpstreamProtocol.MiMoTranscriptions)
        {
            if (!Only(root, "model", "messages", "asr_options", "stream") || OneUserPart(messages) is not { } part ||
                !Only(part, "type", "input_audio") || Read(part, "type") != "input_audio") return false;
            var audio = Get(part, "input_audio");
            return Only(audio, "data", "format") && InlineWave(Read(audio, "data")) &&
                Optional(audio, "format", value => StringValue(value) == "wav") &&
                Params(Get(root, "asr_options"), "language") &&
                Optional(Get(root, "asr_options"), "language", value => Text(StringValue(value), 24));
        }
        var output = Get(root, "audio");
        if (!Only(root, "model", "messages", "audio", "stream") ||
            !Params(output, "format", "voice") || !Optional(output, "format", value => StringValue(value) is "wav" or "mp3" or "pcm" or "pcm16") ||
            !Optional(output, "voice", value => Text(StringValue(value), 128)) ||
            !ArrayOf(messages, 2, value => Only(value, "role", "content") && Read(value, "role") is "user" or "assistant" &&
                 Text(Read(value, "content"), 8192))) return false;
        return Read(messages[messages.GetArrayLength() - 1], "role") == "assistant" &&
            (messages.GetArrayLength() == 1 || Read(messages[0], "role") == "user");
    }

    internal static bool IsValidResponse(UpstreamProtocol protocol, JsonElement root, string key)
    {
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _) || root.TryGetProperty("code", out _) ||
            !BailianSpecialTextWire.HasUnambiguousSafeJson(root, key)) return false;
        var output = Get(root, "output");
        var message = ChoiceMessage(protocol is UpstreamProtocol.MiMoSpeech or UpstreamProtocol.MiMoTranscriptions ? root : output);
        return protocol switch
        {
            UpstreamProtocol.MiMoSpeech => IsAudioBase64(Get(Get(message, "audio"), "data"), key),
            UpstreamProtocol.MiMoTranscriptions => Read(message, "content") is not null,
            UpstreamProtocol.BailianSpeech or UpstreamProtocol.BailianAudio3Speech or UpstreamProtocol.BailianAudio4Speech =>
                BailianAssetUrl.Read(Read(Get(output, "audio"), "url")) is not null &&
                Optional(Get(output, "audio"), "data", value => StringValue(value) == "" || IsAudioBase64(value, key)),
            UpstreamProtocol.BailianTranscriptions => ArrayOf(Get(message, "content"), 16, part => Read(part, "text") is not null),
            UpstreamProtocol.BailianAudio3Transcriptions or UpstreamProtocol.BailianAudio4Transcriptions =>
                Read(output, "text") is not null ||
                ArrayOf(Get(message, "content"), 16, part => Read(part, "text") is not null),
            UpstreamProtocol.BailianImages => ArrayOf(Get(message, "content"), 16, part => BailianAssetUrl.Read(Read(part, "image")) is not null),
            UpstreamProtocol.BailianTextEmbedding or UpstreamProtocol.BailianMultimodalEmbedding =>
                ArrayOf(Get(output.ValueKind == JsonValueKind.Undefined ? root : output, "embeddings"), 100, IsEmbedding),
            UpstreamProtocol.BailianRerank => ArrayOf(Get(output, "results"), 100, IsRank),
            _ => false
        };
    }

    private static bool IsEmbedding(JsonElement item)
    {
        var dense = Get(item, "embedding");
        var sparse = Get(item, "sparse_embedding");
        return (dense.ValueKind != JsonValueKind.Undefined || sparse.ValueKind != JsonValueKind.Undefined) &&
            (dense.ValueKind == JsonValueKind.Undefined || ArrayOf(dense, 8192, Number)) &&
            (sparse.ValueKind == JsonValueKind.Undefined || ArrayOf(sparse, 8192, value =>
                Number(Get(value, "value")) && Get(value, "index").ValueKind == JsonValueKind.Number));
    }

    private static bool IsRank(JsonElement item) => Get(item, "index") is { ValueKind: JsonValueKind.Number } index &&
        index.TryGetInt32(out var i) && i >= 0 && Number(Get(item, "relevance_score"));
    private static bool Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n);

    private static bool MultimodalPart(JsonElement item) => Only(item, "text", "image") && item.EnumerateObject().Count() == 1 &&
        (Text(Read(item, "text"), 16384) || DataUri(Read(item, "image"), "data:image/png;base64,", "data:image/jpeg;base64,"));

    private static bool DataUri(string? value, params string[] prefixes)
    {
        if (value is null || prefixes.FirstOrDefault(p => value.StartsWith(p, StringComparison.Ordinal)) is not { } prefix) return false;
        return value.Length > prefix.Length && value.AsSpan(prefix.Length).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=".AsSpan()) < 0;
    }

    private static bool InlineWave(string? value)
    {
        const string prefix = "data:audio/wav;base64,";
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal) || value.Length > prefix.Length + BailianWaveInput.MaximumBase64Length) return false;
        try { return BailianWaveInput.ReadDurationMilliseconds(Convert.FromBase64String(value[prefix.Length..])) > 0; }
        catch (FormatException) { return false; }
    }

    private static bool IsAudioBase64(JsonElement value, string key)
    {
        if (value.ValueKind != JsonValueKind.String || !value.TryGetBytesFromBase64(out var bytes) || bytes is not { Length: > 0 }) return false;
        return bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(key)) < 0;
    }

    private static JsonElement? OneUserPart(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() != 1) return null;
        var message = messages[0];
        var content = Get(message, "content");
        return Only(message, "role", "content") && Read(message, "role") == "user" &&
            content.ValueKind == JsonValueKind.Array && content.GetArrayLength() == 1 ? content[0] : null;
    }

    private static JsonElement ChoiceMessage(JsonElement root) => Get(root, "choices") is { ValueKind: JsonValueKind.Array } choices &&
        choices.GetArrayLength() == 1 && Read(choices[0], "finish_reason") == "stop" ? Get(choices[0], "message") : default;
    private static bool AsrOptions(JsonElement item) => Params(item, "language", "enable_itn") &&
        Optional(item, "language", value => Text(StringValue(value), 24)) &&
        Optional(item, "enable_itn", value => value.ValueKind is JsonValueKind.False or JsonValueKind.True);
    private static bool Params(JsonElement root, params string[] fields) => root.ValueKind == JsonValueKind.Undefined || Only(root, fields);
    private static bool ScalarParams(JsonElement root, params string[] fields) => root.ValueKind == JsonValueKind.Undefined ||
        Only(root, fields) && root.EnumerateObject().All(field => field.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ||
            Text(StringValue(field.Value), 4096));
    private static bool Only(JsonElement root, params string[] fields) => root.ValueKind == JsonValueKind.Object &&
        root.EnumerateObject().All(field => fields.Contains(field.Name, StringComparer.Ordinal));
    private static bool Optional(JsonElement root, string field, Func<JsonElement, bool> predicate) =>
        root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(field, out var item) || predicate(item);
    private static bool Text(string? text, int max) => text is { Length: > 0 } && text.Length <= max && !string.IsNullOrWhiteSpace(text);
    private static bool TextArray(JsonElement root, int max, int textMax) => ArrayOf(root, max, item => Text(StringValue(item), textMax));
    private static bool ArrayOf(JsonElement root, int max, Func<JsonElement, bool> predicate) => root.ValueKind == JsonValueKind.Array &&
        root.GetArrayLength() is > 0 && root.GetArrayLength() <= max && root.EnumerateArray().All(predicate);
    private static JsonElement Get(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var item) ? item : default;
    private static string? Read(JsonElement root, string name) => StringValue(Get(root, name));
    private static string? StringValue(JsonElement field) => field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    internal static bool TryBuildUpstreamBody(
        UpstreamProtocol protocol,
        JsonElement root,
        string model,
        VendorProtocolDefaultParameters? defaults,
        out byte[] body)
    {
        body = [];
        if (JsonNode.Parse(root.GetRawText()) is not JsonObject obj)
            return false;

        obj["model"] = model;
        if (defaults is not null && !VendorProtocolDefaultParameters.TryValidateForProtocol(protocol, defaults, out defaults, out _))
            defaults = null;

        switch (protocol)
        {
            case UpstreamProtocol.BailianTranscriptions:
                if (defaults is not null && (defaults.Language is not null || defaults.EnableItn is not null))
                {
                    if (!TryEnsureObject(obj, "parameters", out var parameters) ||
                        !TryEnsureObject(parameters, "asr_options", out var asrOptions))
                        return false;
                    SetStringIfMissing(asrOptions, "language", defaults.Language);
                    SetBoolIfMissing(asrOptions, "enable_itn", defaults.EnableItn);
                }
                break;

            case UpstreamProtocol.BailianAudio3Transcriptions:
                if (defaults is not null && (defaults.Format is not null || defaults.SampleRate is not null || defaults.LanguageHints is { Count: > 0 }))
                {
                    if (!TryEnsureObject(obj, "parameters", out var parameters))
                        return false;
                    SetStringIfMissing(parameters, "format", defaults.Format);
                    SetIntIfMissing(parameters, "sample_rate", defaults.SampleRate);
                    SetStringArrayIfMissing(parameters, "language_hints", defaults.LanguageHints);
                }
                break;

            case UpstreamProtocol.BailianAudio4Transcriptions:
                if (defaults is not null &&
                    (defaults.Format is not null || defaults.SampleRate is not null || defaults.Language is not null ||
                     defaults.LanguageHints is { Count: > 0 } || defaults.EnableItn is not null || defaults.EnableDiarization is not null))
                {
                    if (!TryEnsureObject(obj, "parameters", out var parameters))
                        return false;
                    SetStringIfMissing(parameters, "format", defaults.Format);
                    SetIntIfMissing(parameters, "sample_rate", defaults.SampleRate);
                    SetStringIfMissing(parameters, "language", defaults.Language);
                    SetStringArrayIfMissing(parameters, "language_hints", defaults.LanguageHints);
                    SetBoolIfMissing(parameters, "enable_itn", defaults.EnableItn);
                    SetBoolIfMissing(parameters, "enable_diarization", defaults.EnableDiarization);
                }
                break;

            case UpstreamProtocol.MiMoTranscriptions:
                if (defaults?.Language is not null)
                {
                    if (!TryEnsureObject(obj, "asr_options", out var asrOptions))
                        return false;
                    SetStringIfMissing(asrOptions, "language", defaults.Language);
                }
                break;

            case UpstreamProtocol.BailianSpeech:
                if (obj["input"] is not JsonObject bailianSpeechInput)
                    return false;
                if (defaults is not null)
                {
                    SetStringIfMissing(bailianSpeechInput, "voice", defaults.Voice);
                    SetStringIfMissing(bailianSpeechInput, "language_type", defaults.LanguageType);
                }
                if (!HasNonEmptyString(bailianSpeechInput, "voice"))
                    return false;
                break;

            case UpstreamProtocol.BailianAudio3Speech:
                if (obj["input"] is not JsonObject audio3SpeechInput)
                    return false;
                if (defaults is not null)
                {
                    SetStringIfMissing(audio3SpeechInput, "voice", defaults.Voice);
                    SetStringIfMissing(audio3SpeechInput, "format", defaults.Format);
                    SetIntIfMissing(audio3SpeechInput, "sample_rate", defaults.SampleRate);
                }
                if (!HasNonEmptyString(audio3SpeechInput, "voice"))
                    return false;
                break;

            case UpstreamProtocol.BailianAudio4Speech:
                if (obj["input"] is not JsonObject audio4SpeechInput)
                    return false;
                if (defaults is not null)
                {
                    SetStringIfMissing(audio4SpeechInput, "voice", defaults.Voice);
                    SetStringIfMissing(audio4SpeechInput, "format", defaults.Format);
                    SetIntIfMissing(audio4SpeechInput, "sample_rate", defaults.SampleRate);
                    SetStringIfMissing(audio4SpeechInput, "speech_mode", defaults.SpeechMode);
                    SetBoolIfMissing(audio4SpeechInput, "enable_ssml", defaults.EnableSsml);
                }
                if (!HasNonEmptyString(audio4SpeechInput, "voice") && !HasNonEmptyString(audio4SpeechInput, "speaker_timbre"))
                    return false;
                break;

            case UpstreamProtocol.MiMoSpeech:
                if (defaults is not null && (defaults.Voice is not null || defaults.Format is not null))
                {
                    if (!TryEnsureObject(obj, "audio", out var audio))
                        return false;
                    SetStringIfMissing(audio, "voice", defaults.Voice);
                    SetStringIfMissing(audio, "format", defaults.Format);
                }
                break;
        }

        body = JsonSerializer.SerializeToUtf8Bytes(obj);
        return true;
    }

    private static bool TryEnsureObject(JsonObject parent, string key, out JsonObject child)
    {
        if (!parent.TryGetPropertyValue(key, out var existing) || existing is null)
        {
            child = new JsonObject();
            parent[key] = child;
            return true;
        }

        if (existing is JsonObject existingObject)
        {
            child = existingObject;
            return true;
        }

        child = null!;
        return false;
    }

    private static void SetStringIfMissing(JsonObject target, string key, string? value)
    {
        if (value is not null && !target.ContainsKey(key))
            target[key] = value;
    }

    private static void SetIntIfMissing(JsonObject target, string key, int? value)
    {
        if (value is { } number && !target.ContainsKey(key))
            target[key] = number;
    }

    private static void SetBoolIfMissing(JsonObject target, string key, bool? value)
    {
        if (value is { } flag && !target.ContainsKey(key))
            target[key] = flag;
    }

    private static void SetStringArrayIfMissing(JsonObject target, string key, IReadOnlyList<string>? values)
    {
        if (values is not { Count: > 0 } || target.ContainsKey(key))
            return;
        var array = new JsonArray();
        foreach (var value in values)
            array.Add(value);
        target[key] = array;
    }

    private static bool HasNonEmptyString(JsonObject target, string key)
        => target.TryGetPropertyValue(key, out var node) &&
           node is JsonValue val &&
           val.TryGetValue<string>(out var text) &&
           !string.IsNullOrWhiteSpace(text);

    private static IResult Error(int status, string error)
        => Results.Json(OpenAiApiErrorResponse.Create("The vendor-native model request could not be completed.", error), statusCode: status);
}
