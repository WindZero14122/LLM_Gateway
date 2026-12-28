using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Server.BailianSpecial;
using Microsoft.AspNetCore.WebUtilities;

namespace LLMGateway.Server.Media.Compatible;

internal sealed record CompatibleMediaResult(int Status, string? Error = null, byte[]? Body = null,
    string ContentType = "application/json") : ICompatibleMediaOutcome;

internal sealed class CompatibleMediaService(CompatibleMediaDispatch dispatch)
{
    private const int MaximumJsonRequest = 128 * 1024;
    private const int MaximumAudioUpload = 24 * 1024 * 1024;
    private const int MaximumImageResponse = 24 * 1024 * 1024;
    private const int MaximumAudioResponse = 16 * 1024 * 1024;
    private const int MaximumTranscriptResponse = 2 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> ImageOptions = new(StringComparer.Ordinal)
    {
        "model", "prompt", "size", "n", "quality", "style", "response_format", "output_format", "output_compression",
        "background", "moderation", "user", "stream"
    };
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.Ordinal)
    { "model", "input", "voice", "instructions", "speed", "response_format", "stream_format" };
    private static readonly HashSet<string> TranscriptionOptions = new(StringComparer.Ordinal)
    { "model", "language", "prompt", "temperature", "response_format", "stream" };
    private static readonly HashSet<string> AudioTypes = new(StringComparer.OrdinalIgnoreCase)
    { "audio/wav", "audio/x-wav", "audio/wave", "audio/mpeg", "audio/mp3", "audio/mp4", "audio/m4a", "audio/x-m4a", "audio/aac",
      "audio/flac", "audio/x-flac", "audio/ogg", "audio/opus", "audio/webm", "audio/pcm", "audio/l16", "video/mp4", "video/webm" };

    internal async Task<CompatibleMediaResult> ExecuteAsync(HttpRequest request, ModelType type,
        GatewayAuthenticationPartition? partition, CancellationToken caller)
    {
        if (request.Headers.ContentEncoding.Count != 0 || request.QueryString.HasValue)
            return new(415, "media_request_encoding_unsupported");

        Request? payload;
        try
        {
            if (type == ModelType.SpeechRecognition)
            {
                if (!HasMultipartContentType(request.ContentType)) return new(415, "media_multipart_required");
                payload = await ReadTranscriptionAsync(request, caller).ConfigureAwait(false);
            }
            else
            {
                if (!request.HasJsonContentType()) return new(415, "media_json_required");
                payload = await ReadJsonAsync(request, type, caller).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException or InvalidDataException or InvalidOperationException or FormatException)
        { return new(400, "media_request_invalid"); }
        if (payload is null) return new(400, "media_request_invalid");

        return await dispatch.RunAsync<CompatibleMediaResult>(payload.Model, type, partition, caller,
            static (status, code) => new(status, code), async session =>
            {
                using var outgoing = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
                {
                    Content = payload.CreateContent(session.Model.ModelId)
                };
                using var response = await session.SendAsync(outgoing).ConfigureAwait(false);
                if ((int)response.StatusCode == 429) return new(429, "media_upstream_rate_limited");
                if ((int)response.StatusCode != 200 || response.Content.Headers.ContentEncoding.Count != 0)
                    return new(502, "media_upstream_rejected");

                var maximum = type switch
                {
                    ModelType.ImageGeneration => MaximumImageResponse,
                    ModelType.SpeechSynthesis => MaximumAudioResponse,
                    _ => MaximumTranscriptResponse
                };
                if (response.Content.Headers.ContentLength > maximum) return new(502, "media_response_too_large");
                await using var stream = await response.Content.ReadAsStreamAsync(session.Token).ConfigureAwait(false);
                byte[] body;
                try { body = await CompatibleVideoRequest.ReadBoundedAsync(stream, maximum, session.Token).ConfigureAwait(false); }
                catch (BadHttpRequestException) { return new(502, "media_response_too_large"); }
                var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                return TryValidateResponse(type, payload.Format, mime, body, session.Credential.ApiKey, out var safeMime)
                    ? new(200, Body: body, ContentType: safeMime!) : new(502, "media_response_invalid");
            }).ConfigureAwait(false);
    }

    private sealed record Request(string Model, string? Format, Func<string, HttpContent> CreateContent);

    private static async Task<Request?> ReadJsonAsync(HttpRequest request, ModelType type, CancellationToken token)
    {
        var raw = await RequestBodyReader.ReadUtf8PayloadAsync(request, MaximumJsonRequest, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        var allowed = type == ModelType.ImageGeneration ? ImageOptions : SpeechOptions;
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (root.EnumerateObject().Any(field => !allowed.Contains(field.Name) || !names.Add(field.Name) ||
                field.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)) return null;
        var model = ReadString(root, "model");
        if (!IsModel(model)) return null;
        if (type == ModelType.ImageGeneration)
        {
            if (!IsText(ReadString(root, "prompt"), 32_768) ||
                root.TryGetProperty("stream", out var stream) && stream.ValueKind != JsonValueKind.False ||
                root.TryGetProperty("n", out var n) && (n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var count) || count is < 1 or > 10)) return null;
        }
        else if (!IsText(ReadString(root, "input"), 32_768) || !IsText(ReadString(root, "voice"), 256) ||
                 root.TryGetProperty("stream_format", out _) && ReadString(root, "stream_format") != "audio") return null;

        var format = ReadString(root, "response_format");
        if (root.TryGetProperty("response_format", out _) && (type == ModelType.ImageGeneration
                ? format is not ("url" or "b64_json") : AudioMime(format) is null)) return null;
        var copy = root.Clone();
        return new(model!, format, upstream =>
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var field in copy.EnumerateObject())
                    if (field.NameEquals("model")) writer.WriteString("model", upstream);
                    else field.WriteTo(writer);
                writer.WriteEndObject();
            }
            var content = new ByteArrayContent(buffer.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return content;
        });
    }

    private static bool HasMultipartContentType(string? input)
        => MediaTypeHeaderValue.TryParse(input, out var type) &&
            string.Equals(type.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase);

    private static async Task<Request?> ReadTranscriptionAsync(HttpRequest request, CancellationToken token)
    {
        var type = MediaTypeHeaderValue.Parse(request.ContentType!);
        var boundaries = type.Parameters.Where(parameter => string.Equals(parameter.Name, "boundary", StringComparison.OrdinalIgnoreCase)).ToArray();
        var boundary = boundaries.Length == 1 ? boundaries[0].Value?.Trim('"') : null;
        if (boundary is not { Length: > 0 and <= 70 } || boundary.Any(static value => char.IsControl(value) || value > 127)) return null;
        if (request.ContentLength > MaximumAudioUpload + 128 * 1024L) throw new BadHttpRequestException("Audio request too large.", 413);
        var reader = new MultipartReader(boundary, request.Body) { HeadersCountLimit = 8, HeadersLengthLimit = 8192 };
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[]? bytes = null;
        string? mime = null;
        string? extension = null;
        while (await reader.ReadNextSectionAsync(token).ConfigureAwait(false) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                !string.Equals(disposition.DispositionType, "form-data", StringComparison.OrdinalIgnoreCase)) return null;
            var name = disposition.Name?.Trim('"');
            var file = disposition.FileNameStar ?? disposition.FileName?.Trim('"');
            if (name == "file" && file is not null && bytes is null)
            {
                extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension is not (".wav" or ".mp3" or ".mp4" or ".m4a" or ".mpeg" or ".mpga" or ".webm" or ".ogg" or ".flac"))
                    return null;
                mime = MediaTypeHeaderValue.TryParse(section.ContentType, out var contentType) ? contentType.MediaType : null;
                if (mime is not null && !AudioTypes.Contains(mime) && mime != "application/octet-stream") return null;
                bytes = await CompatibleVideoRequest.ReadBoundedAsync(section.Body, MaximumAudioUpload, token).ConfigureAwait(false);
                if (bytes.Length == 0) return null;
            }
            else
            {
                if (file is not null || name is null || !TranscriptionOptions.Contains(name) || fields.ContainsKey(name)) return null;
                fields.Add(name, StrictUtf8.GetString(await CompatibleVideoRequest.ReadBoundedAsync(section.Body, 16 * 1024, token).ConfigureAwait(false)));
            }
        }
        var model = fields.GetValueOrDefault("model");
        var format = fields.GetValueOrDefault("response_format");
        if (!IsModel(model) || bytes is null ||
            fields.TryGetValue("stream", out var stream) && stream != "false" ||
            format is not (null or "json" or "verbose_json" or "diarized_json" or "text" or "vtt" or "srt")) return null;
        return new(model!, format, upstream =>
        {
            var multipart = new MultipartFormDataContent();
            foreach (var (name, value) in fields)
                multipart.Add(new StringContent(name == "model" ? upstream : value, Encoding.UTF8), name);
            var audio = new ByteArrayContent(bytes);
            audio.Headers.ContentType = new MediaTypeHeaderValue(mime ?? "application/octet-stream");
            multipart.Add(audio, "file", "audio" + extension);
            return multipart;
        });
    }

    private static bool TryValidateResponse(ModelType type, string? format, string? mime, byte[] body,
        string providerKey, out string? safeMime)
    {
        safeMime = null;
        if (body.Length == 0 || mime is null) return false;
        var key = Encoding.UTF8.GetBytes(providerKey);
        try
        {
            if (body.AsSpan().IndexOf(key) >= 0) return false;
            if (type == ModelType.SpeechSynthesis)
            {
                var expected = AudioMime(format ?? "mp3")!;
                if (!AudioTypes.Contains(mime) && mime != "application/octet-stream" ||
                    !MatchesAudioSignature(format ?? "mp3", body)) return false;
                safeMime = expected;
                return true;
            }

            if (type == ModelType.SpeechRecognition && format is "text" or "srt" or "vtt")
            {
                if (mime is not ("text/plain" or "text/vtt" or "application/x-subrip")) return false;
                var value = StrictUtf8.GetString(body);
                if (string.IsNullOrWhiteSpace(value) || value.Contains('\0')) return false;
                safeMime = format == "vtt" ? "text/vtt" : format == "srt" ? "application/x-subrip" : "text/plain";
                return true;
            }

            if (mime != "application/json") return false;
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 24 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _) ||
                !BailianSpecialTextWire.HasUnambiguousSafeJson(root, providerKey)) return false;
            if (type == ModelType.ImageGeneration)
            {
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                    data.GetArrayLength() is < 1 or > 10) return false;
                foreach (var item in data.EnumerateArray())
                    if (item.ValueKind != JsonValueKind.Object || !ValidImage(item, format, key)) return false;
            }
            else if (ReadString(root, "text") is null) return false;
            safeMime = "application/json";
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or DecoderFallbackException)
        { return false; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static bool ValidImage(JsonElement item, string? format, ReadOnlySpan<byte> key)
    {
        var hasBytes = item.TryGetProperty("b64_json", out var encoded);
        var hasUrl = item.TryGetProperty("url", out var urlField);
        if (hasBytes == hasUrl || item.EnumerateObject().Any(field => field.Name is not ("b64_json" or "url" or "revised_prompt") ||
            field.Value.ValueKind != JsonValueKind.String)) return false;
        if (hasBytes)
        {
            if (format == "url" || !encoded.TryGetBytesFromBase64(out var bytes) || bytes is null) return false;
            try { return IsImageBytes(bytes) && bytes.AsSpan().IndexOf(key) < 0; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return format != "b64_json" && Uri.TryCreate(urlField.GetString(), UriKind.Absolute, out var url) &&
            url.Scheme == Uri.UriSchemeHttps && url.Host.Length > 0 && url.UserInfo.Length == 0;
    }

    private static bool IsImageBytes(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 24 && (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && bytes[12..16].SequenceEqual("IHDR"u8) ||
            bytes.StartsWith(new byte[] { 255, 216, 255 }) && bytes[^2..].SequenceEqual(new byte[] { 255, 217 }) ||
            bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));

    private static string? AudioMime(string? format) => format switch
    {
        "mp3" => "audio/mpeg", "opus" => "audio/ogg", "aac" => "audio/aac", "flac" => "audio/flac",
        "wav" => "audio/wav", "pcm" => "audio/pcm", _ => null
    };

    private static bool MatchesAudioSignature(string format, ReadOnlySpan<byte> body) => format switch
    {
        "mp3" => body.StartsWith("ID3"u8) || body.Length > 2 && body[0] == 0xff && (body[1] & 0xe0) == 0xe0,
        "opus" => body.StartsWith("OggS"u8),
        "aac" => body.Length > 2 && body[0] == 0xff && (body[1] & 0xf6) == 0xf0,
        "flac" => body.StartsWith("fLaC"u8),
        "wav" => body.Length >= 12 && body.StartsWith("RIFF"u8) && body[8..].StartsWith("WAVE"u8),
        "pcm" => body.Length % 2 == 0,
        _ => false
    };

    private static string? ReadString(JsonElement value, string name)
        => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static bool IsText(string? value, int maximum) => value is { Length: > 0 } && value.Length <= maximum && !string.IsNullOrWhiteSpace(value);
    private static bool IsModel(string? value)
        => IsText(value, 128) && value == value!.Trim() && !value.Any(char.IsControl);
}
