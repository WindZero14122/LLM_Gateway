using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace LLMGateway.Server.Media.Compatible;

internal sealed record CompatibleVideoRequest(string PublicModelId, JsonElement? Json,
    IReadOnlyDictionary<string, string>? Parts = null, byte[]? Image = null, string? ImageType = null)
{
    private const int MaximumJsonBytes = 64 * 1024;
    private const int MaximumImageBytes = 4 * 1024 * 1024;
    private static readonly HashSet<string> TextFields = new(StringComparer.Ordinal) { "model", "prompt", "size", "seconds" };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<CompatibleVideoRequest?> ReadAsync(HttpRequest request, CancellationToken token)
    {
        if (request.HasJsonContentType())
        {
            var raw = await RequestBodyReader.ReadUtf8PayloadAsync(request, MaximumJsonBytes, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!TextFields.Contains(property.Name) ||
                    !(property.Value.ValueKind == JsonValueKind.String || property.NameEquals("seconds") &&
                        property.Value.ValueKind == JsonValueKind.Number) ||
                    !fields.TryAdd(property.Name, property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()! : property.Value.GetRawText())) return null;
            }
            return TryValidate(fields, out var model) ? new(model!, root.Clone()) : null;
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase)) return null;
        var boundaries = contentType.Parameters.Where(parameter => string.Equals(parameter.Name, "boundary", StringComparison.OrdinalIgnoreCase)).ToArray();
        var boundary = boundaries.Length == 1 ? boundaries[0].Value?.Trim('"') : null;
        if (boundary is not { Length: > 0 and <= 70 } || boundary.Any(static value => char.IsControl(value) || value > 127))
            return null;
        if (request.ContentLength > MaximumImageBytes + 128 * 1024L) throw new BadHttpRequestException("Video request too large.", 413);

        var reader = new MultipartReader(boundary, request.Body) { HeadersCountLimit = 8, HeadersLengthLimit = 8192 };
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[]? image = null;
        string? imageType = null;
        while (await reader.ReadNextSectionAsync(token).ConfigureAwait(false) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                !string.Equals(disposition.DispositionType, "form-data", StringComparison.OrdinalIgnoreCase)) return null;
            var name = disposition.Name?.Trim('"');
            var hasFile = disposition.FileName is not null || disposition.FileNameStar is not null;
            if (name == "input_reference" && hasFile && image is null)
            {
                if (!MediaTypeHeaderValue.TryParse(section.ContentType, out var imageHeader)) return null;
                imageType = imageHeader.MediaType?.ToLowerInvariant();
                image = await ReadBoundedAsync(section.Body, MaximumImageBytes, token).ConfigureAwait(false);
                if (!(imageType == "image/png" && image.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                      imageType == "image/jpeg" && image.AsSpan().StartsWith(new byte[] { 255, 216, 255 }) ||
                      imageType == "image/webp" && image.Length >= 12 && image.AsSpan().StartsWith("RIFF"u8) &&
                      image.AsSpan(8, 4).SequenceEqual("WEBP"u8))) return null;
            }
            else
            {
                if (hasFile || name is null || !TextFields.Contains(name) || parts.ContainsKey(name)) return null;
                var body = await ReadBoundedAsync(section.Body, 16 * 1024, token).ConfigureAwait(false);
                parts.Add(name, StrictUtf8.GetString(body));
            }
        }
        return TryValidate(parts, out var publicModel) ? new(publicModel!, null, parts, image, imageType) : null;
    }

    private static bool TryValidate(IReadOnlyDictionary<string, string> fields, out string? model)
    {
        model = fields.GetValueOrDefault("model");
        return model is { Length: > 0 and <= 128 } && model == model.Trim() && !model.Any(char.IsControl) &&
            fields.GetValueOrDefault("prompt") is { Length: > 0 and <= 8192 } prompt && !string.IsNullOrWhiteSpace(prompt) &&
            (!fields.TryGetValue("seconds", out var seconds) || seconds.Length is > 0 and <= 4 && seconds.All(char.IsAsciiDigit)) &&
            (!fields.TryGetValue("size", out var size) || size.Length is > 2 and <= 16 &&
             size.Count(static value => value == 'x') == 1 && char.IsAsciiDigit(size[0]) && char.IsAsciiDigit(size[^1]) &&
             size.All(static value => char.IsAsciiDigit(value) || value == 'x'));
    }

    internal HttpContent WithUpstreamModel(string upstreamModel)
    {
        if (Json is { } json)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var property in json.EnumerateObject())
                    if (property.NameEquals("model")) writer.WriteString("model", upstreamModel);
                    else property.WriteTo(writer);
                writer.WriteEndObject();
            }
            var body = new ByteArrayContent(stream.ToArray());
            body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return body;
        }

        var multipart = new MultipartFormDataContent();
        foreach (var (name, value) in Parts!)
            multipart.Add(new StringContent(name == "model" ? upstreamModel : value, Encoding.UTF8), name);
        if (Image is not null)
        {
            var content = new ByteArrayContent(Image);
            content.Headers.ContentType = new MediaTypeHeaderValue(ImageType!);
            multipart.Add(content, "input_reference", ImageType == "image/png" ? "reference.png" :
                ImageType == "image/jpeg" ? "reference.jpg" : "reference.webp");
        }
        return multipart;
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximumBytes, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        for (var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false); read != 0;
             read = await stream.ReadAsync(buffer, token).ConfigureAwait(false))
        {
            if (output.Length + read > maximumBytes) throw new BadHttpRequestException("Video request too large.", 413);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
