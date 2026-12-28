using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LLMGateway.Server.Media.Compatible;

internal sealed record CompatibleVideoJobProjection(string UpstreamId, string Status, byte[] ResponseBody);

internal sealed record CompatibleVideoJobLookup(string UpstreamId, BailianVideoJobs.Binding Binding);

/// <summary>Owns compatible-video job leases and validates/project upstream job representations.</summary>
internal sealed class CompatibleVideoWire
{
    internal const int MaximumJobResponseBytes = 256 * 1024;
    internal const string SanitizedErrorCode = "upstream_video_failed";
    internal const string SanitizedErrorMessage = "Video generation failed.";
    private const int MaximumIdCharacters = 128;
    private const int MaximumModelCharacters = 512;
    private const int MaximumEmbeddedJsonDepth = 4;

    private readonly BailianVideoJobs _jobs = new();

    internal string? Reserve(string owner, BailianVideoJobs.Binding binding, DateTimeOffset now)
        => _jobs.Reserve(owner, binding, now);

    internal bool Publish(string gatewayJobId, string upstreamVideoId, DateTimeOffset now)
    {
        if (!IsSafeId(gatewayJobId) || !IsSafeId(upstreamVideoId)) return false;
        _jobs.Publish(gatewayJobId, upstreamVideoId, now);
        return true;
    }

    internal (int Status, CompatibleVideoJobLookup? Job) BeginPoll(string gatewayJobId, string owner,
        DateTimeOffset now, bool content = false)
    {
        if (!IsSafeId(gatewayJobId)) return (404, null);
        var (status, lookup) = _jobs.BeginPoll(gatewayJobId, owner, now, content);
        if (lookup is null) return (status, null);
        return IsSafeId(lookup.UpstreamTaskId)
            ? (status, new CompatibleVideoJobLookup(lookup.UpstreamTaskId, lookup.Binding))
            : (404, null);
    }

    internal void EndPoll(string gatewayJobId, DateTimeOffset now, bool content = false)
        => _jobs.EndPoll(gatewayJobId, now, content);

    internal void Abandon(string gatewayJobId)
        => _jobs.Abandon(gatewayJobId);

    internal static bool TryProjectJob(ReadOnlyMemory<byte> upstreamJson, string? expectedUpstreamId,
        string gatewayJobId, string publicModel, string providerKey, out CompatibleVideoJobProjection? projection)
    {
        projection = null;
        if (upstreamJson.Length is 0 or > MaximumJobResponseBytes || !IsSafeId(gatewayJobId) ||
            expectedUpstreamId is not null && !IsSafeId(expectedUpstreamId) ||
            !IsSafeText(publicModel, MaximumModelCharacters) || string.IsNullOrEmpty(providerKey))
            return false;

        try
        {
            using var document = JsonDocument.Parse(upstreamJson, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ContainsDuplicateOrProviderKey(root, providerKey, 0)) return false;

            string? upstreamId = null;
            string? status = null;
            var hasModel = false;
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "id":
                        upstreamId = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : null;
                        if (!IsSafeId(upstreamId)) return false;
                        break;
                    case "status":
                        status = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : null;
                        if (status is not ("queued" or "in_progress" or "completed" or "failed")) return false;
                        break;
                    case "model":
                        hasModel = true;
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            !IsSafeText(property.Value.GetString(), MaximumModelCharacters)) return false;
                        break;
                    case "object":
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            !string.Equals(property.Value.GetString(), "video", StringComparison.Ordinal)) return false;
                        break;
                    case "created_at":
                    case "completed_at":
                    case "expires_at":
                        if (!IsTimestamp(property.Value)) return false;
                        break;
                    case "progress":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out var progress) || progress is < 0 or > 100) return false;
                        break;
                    case "seconds":
                        if (!IsSeconds(property.Value)) return false;
                        break;
                    case "size":
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            !IsSafeLabel(property.Value.GetString(), 32)) return false;
                        break;
                    case "error":
                        break;
                    default:
                        return false;
                }
            }

            if (upstreamId is null || status is null ||
                expectedUpstreamId is not null && !string.Equals(upstreamId, expectedUpstreamId, StringComparison.Ordinal))
                return false;

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                {
                    switch (property.Name)
                    {
                        case "id":
                            writer.WriteString("id", gatewayJobId);
                            break;
                        case "model" when hasModel:
                            writer.WriteString("model", publicModel);
                            break;
                        case "error" when property.Value.ValueKind != JsonValueKind.Null:
                            writer.WriteStartObject("error");
                            writer.WriteString("code", SanitizedErrorCode);
                            writer.WriteString("message", SanitizedErrorMessage);
                            writer.WriteEndObject();
                            break;
                        default:
                            property.WriteTo(writer);
                            break;
                    }
                }
                writer.WriteEndObject();
            }

            var responseBody = buffer.ToArray();
            using var projected = JsonDocument.Parse(responseBody);
            if (ContainsProviderKey(projected.RootElement, providerKey)) return false;
            projection = new CompatibleVideoJobProjection(upstreamId, status, responseBody);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool IsValidMp4Content(string? contentType, ReadOnlySpan<byte> body)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var parsedType) ||
            !string.Equals(parsedType.MediaType, "video/mp4", StringComparison.OrdinalIgnoreCase) || body.Length < 16 ||
            !body.Slice(4, 4).SequenceEqual("ftyp"u8))
            return false;

        var shortSize = BinaryPrimitives.ReadUInt32BigEndian(body[..4]);
        ulong declaredSize;
        var brandOffset = 8;
        if (shortSize == 1)
        {
            if (body.Length < 24) return false;
            declaredSize = BinaryPrimitives.ReadUInt64BigEndian(body.Slice(8, 8));
            if (declaredSize < 24) return false;
            brandOffset = 16;
        }
        else
        {
            declaredSize = shortSize;
            if (declaredSize < 16) return false;
        }

        if (declaredSize > (ulong)body.Length) return false;
        return body.Slice(brandOffset, 4).ToArray().All(static value => value is >= 0x20 and <= 0x7e);
    }

    private static bool IsSafeId(string? value)
        => value is { Length: > 0 and <= MaximumIdCharacters } &&
           value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static bool IsSafeText(string? value, int maximumLength)
        => value is { Length: > 0 } && value.Length <= maximumLength && !value.Any(char.IsControl);

    private static bool IsSafeLabel(string? value, int maximumLength)
        => value is { Length: > 0 } && value.Length <= maximumLength &&
           value.All(static character => char.IsAsciiLetterOrDigit(character) || character is 'x' or '-' or '_');

    private static bool IsTimestamp(JsonElement value)
        => value.ValueKind == JsonValueKind.Null ||
           value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var timestamp) && timestamp >= 0;

    private static bool IsSeconds(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetInt32(out var seconds) && seconds is > 0 and <= 3600;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 4 } text ||
            !text.All(char.IsAsciiDigit)) return false;
        return int.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed is > 0 and <= 3600;
    }

    private static bool ContainsDuplicateOrProviderKey(JsonElement value, string providerKey, int embeddedJsonDepth)
    {
        if (value.ValueKind == JsonValueKind.String)
            return ContainsProviderKey(value, providerKey, embeddedJsonDepth);
        if (value.ValueKind == JsonValueKind.Number)
            return value.GetRawText().Contains(providerKey, StringComparison.Ordinal);
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name.Contains(providerKey, StringComparison.Ordinal) || !names.Add(property.Name) ||
                    ContainsDuplicateOrProviderKey(property.Value, providerKey, embeddedJsonDepth)) return true;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (ContainsDuplicateOrProviderKey(item, providerKey, embeddedJsonDepth)) return true;
        }
        return false;
    }

    private static bool ContainsProviderKey(JsonElement value, string providerKey, int embeddedJsonDepth = 0)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (text?.Contains(providerKey, StringComparison.Ordinal) == true) return true;
            if (text is null) return false;
            var candidate = text.AsSpan().TrimStart();
            if (candidate.IsEmpty || candidate[0] is not ('{' or '[')) return false;
            if (embeddedJsonDepth >= MaximumEmbeddedJsonDepth) return true;
            try
            {
                if (candidate.Length > MaximumJobResponseBytes) return true;
                using var nested = JsonDocument.Parse(candidate.ToString(), new JsonDocumentOptions { MaxDepth = 16 });
                return ContainsDuplicateOrProviderKey(nested.RootElement, providerKey, embeddedJsonDepth + 1);
            }
            catch (JsonException)
            {
                return false;
            }
        }
        if (value.ValueKind == JsonValueKind.Number)
            return value.GetRawText().Contains(providerKey, StringComparison.Ordinal);
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
                if (property.Name.Contains(providerKey, StringComparison.Ordinal) ||
                    ContainsProviderKey(property.Value, providerKey, embeddedJsonDepth)) return true;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (ContainsProviderKey(item, providerKey, embeddedJsonDepth)) return true;
        }
        return false;
    }
}
