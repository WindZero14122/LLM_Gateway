using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;

namespace LLMGateway.Server.BailianSpecial;

internal sealed record TextSpecialRequest(string PublicModel, ModelType Operation, int ItemCount, JsonElement Payload,
    int? TopN = null, int? Dimensions = null, string? EncodingFormat = null)
{
    internal byte[] WithUpstreamModel(string upstreamModel)
    {
        using var body = new MemoryStream();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            foreach (var field in Payload.EnumerateObject())
            {
                if (field.NameEquals("model")) writer.WriteString("model", upstreamModel);
                else field.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return body.ToArray();
    }
}

internal static class BailianSpecialTextWire
{
    internal const int MaximumRequestBytes = 256 * 1024;
    internal const int MaximumResponseBytes = 2 * 1024 * 1024;
    private const int MaximumItemCharacters = 16_384;
    private const int MaximumVectorDimensions = 8192;

    internal static bool TryReadRequest(JsonElement body, ModelType operation, out TextSpecialRequest? request)
    {
        request = null;
        if (body.ValueKind != JsonValueKind.Object ||
            operation is not (ModelType.Embedding or ModelType.Rerank))
            return false;

        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in body.EnumerateObject())
            {
                if (!names.Add(property.Name) || (operation == ModelType.Embedding
                    ? property.Name is not ("model" or "input" or "encoding_format" or "dimensions")
                    : property.Name is not ("model" or "query" or "documents" or "top_n" or "return_documents" or "instruct")))
                    return false;
            }

            var model = ReadString(body, "model");
            if (model is not { Length: > 0 and <= 128 } || model != model.Trim() || model.Any(char.IsControl))
                return false;
            if (operation == ModelType.Embedding)
            {
                var encodingFormat = ReadString(body, "encoding_format");
                if (body.TryGetProperty("encoding_format", out _) && encodingFormat is not ("float" or "base64")) return false;
                int? dimensions = null;
                if (body.TryGetProperty("dimensions", out var dimension))
                {
                    if (dimension.ValueKind != JsonValueKind.Number || !dimension.TryGetInt32(out var size) ||
                        size is < 1 or > MaximumVectorDimensions) return false;
                    dimensions = size;
                }
                if (!body.TryGetProperty("input", out var input)) return false;
                if (input.ValueKind == JsonValueKind.String && ReadText(input) is not null)
                {
                    request = new(model, operation, 1, body.Clone(), Dimensions: dimensions, EncodingFormat: encodingFormat);
                    return true;
                }
                if (!TryReadTexts(input, 64, out var count)) return false;
                request = new(model, operation, count, body.Clone(), Dimensions: dimensions, EncodingFormat: encodingFormat);
                return true;
            }

            if (body.TryGetProperty("return_documents", out var rd) && rd.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            if (body.TryGetProperty("instruct", out var instruction) && ReadText(instruction) is null) return false;
            var query = body.TryGetProperty("query", out var node) ? ReadText(node) : null;
            if (query is null || !body.TryGetProperty("documents", out var docs) || !TryReadTexts(docs, 100, out var documentCount))
                return false;
            int? topN = null;
            if (body.TryGetProperty("top_n", out var top))
            {
                if (top.ValueKind != JsonValueKind.Number || !top.TryGetInt32(out var count) ||
                    count is < 1 or > 500) return false;
                topN = count;
            }
            request = new(model, operation, documentCount, body.Clone(), topN);
            return true;
        }
        catch (InvalidOperationException)
        {
            // Some malformed escaped Unicode is only rejected when System.Text.Json decodes the name or value.
            return false;
        }
    }

    internal static bool TryValidateResponse(JsonElement body, TextSpecialRequest request, string providerKey,
        out UsageTokens tokens, bool genericRerank = false)
    {
        tokens = UsageTokens.Unknown;
        var keyBytes = Encoding.UTF8.GetBytes(providerKey);
        try
        {
            if (body.ValueKind != JsonValueKind.Object || !HasUnambiguousSafeJson(body, providerKey) ||
                ((!genericRerank || body.TryGetProperty("object", out _)) && ReadString(body, "object") != "list") ||
                ((!genericRerank || body.TryGetProperty("model", out _)) && !IsResponseIdentifier(ReadString(body, "model"))) ||
                body.TryGetProperty("id", out _) && !IsResponseIdentifier(ReadString(body, "id")))
                return false;

            if (request.Operation == ModelType.Embedding)
            {
                if (!HasOnlyFields(body, "object", "model", "id", "data", "usage") ||
                    !body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                    data.GetArrayLength() != request.ItemCount) return false;
                var indexes = new HashSet<int>();
                var dimensions = 0;
                foreach (var item in data.EnumerateArray())
                {
                    if (!HasOnlyFields(item, "object", "index", "embedding") || ReadString(item, "object") != "embedding" ||
                        !TryReadIndex(item, request.ItemCount, out var index) || !indexes.Add(index) ||
                        !item.TryGetProperty("embedding", out var vector) ||
                        !TryReadVectorDimensions(vector, request.EncodingFormat, keyBytes, out var actual) ||
                        (request.Dimensions is { } expected && expected != actual) ||
                        (dimensions != 0 && dimensions != actual)) return false;
                    dimensions = actual;
                }
            }
            else if (request.Operation == ModelType.Rerank)
            {
                if (!HasOnlyFields(body, "object", "model", "id", "results", "usage") ||
                    !body.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array ||
                    results.GetArrayLength() != Math.Min(request.TopN ?? request.ItemCount, request.ItemCount)) return false;
                var seen = new HashSet<int>();
                var previous = double.PositiveInfinity;
                var expectsDocuments = request.Payload.TryGetProperty("return_documents", out var requested) &&
                    requested.ValueKind == JsonValueKind.True;
                foreach (var item in results.EnumerateArray())
                {
                    if (!HasOnlyFields(item, "index", "relevance_score", "document") ||
                        !TryReadIndex(item, request.ItemCount, out var index) || !seen.Add(index) ||
                        !item.TryGetProperty("relevance_score", out var value) || value.ValueKind != JsonValueKind.Number ||
                        !value.TryGetDouble(out var score) || !double.IsFinite(score) || score is < 0 or > 1 || score > previous)
                        return false;
                    previous = score;
                    if (item.TryGetProperty("document", out var document) != expectsDocuments) return false;
                    if (expectsDocuments && (!HasOnlyFields(document, "text") ||
                        !string.Equals(ReadString(document, "text"), request.Payload.GetProperty("documents")[index].GetString(),
                            StringComparison.Ordinal))) return false;
                }
            }
            else return false;

            return TryReadUsage(body, out tokens);
        }
        catch (InvalidOperationException)
        {
            return false; // Includes strings whose escaped Unicode could not be decoded safely.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    internal static bool HasUnambiguousSafeJson(JsonElement value, string providerKey)
    {
        bool IsSafe(string? text) => text is not null &&
            (providerKey.Length == 0 || !text.Contains(providerKey, StringComparison.Ordinal));

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                    if (!IsSafe(property.Name) || !names.Add(property.Name) ||
                        !HasUnambiguousSafeJson(property.Value, providerKey))
                        return false;
                return true;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    if (!HasUnambiguousSafeJson(item, providerKey)) return false;
                return true;
            case JsonValueKind.String:
                return IsSafe(value.GetString());
            default:
                return true;
        }
    }

    private static bool HasOnlyFields(JsonElement obj, params string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in obj.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal)) return false;
        return true;
    }

    private static bool IsResponseIdentifier(string? value)
        => value is { Length: > 0 and <= 256 } && !value.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c));

    private static bool TryReadVectorDimensions(JsonElement vector, string? encoding, ReadOnlySpan<byte> key, out int dimensions)
    {
        dimensions = 0;
        if (vector.ValueKind == JsonValueKind.Array && vector.GetArrayLength() is > 0 and <= MaximumVectorDimensions)
        {
            foreach (var number in vector.EnumerateArray())
                if (number.ValueKind != JsonValueKind.Number || !number.TryGetSingle(out var value) ||
                    !float.IsFinite(value)) return false;
            dimensions = vector.GetArrayLength();
            return true;
        }
        if (encoding == "float" || vector.ValueKind != JsonValueKind.String ||
            vector.GetString() is not { Length: > 0 and <= 44_000 } ||
            !vector.TryGetBytesFromBase64(out var bytes) || bytes is null)
            return false;
        try
        {
            if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0 || bytes.Length / sizeof(float) > MaximumVectorDimensions ||
                !key.IsEmpty && bytes.AsSpan().IndexOf(key) >= 0) return false;
            for (var offset = 0; offset < bytes.Length; offset += sizeof(float))
                if (!float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset, sizeof(float))))) return false;
            dimensions = bytes.Length / sizeof(float);
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string? ReadString(JsonElement body, string name)
        => body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadText(JsonElement value)
        => value.ValueKind == JsonValueKind.String &&
           value.GetString() is { Length: > 0 and <= MaximumItemCharacters } text &&
           !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool TryReadTexts(JsonElement value, int max, out int count)
    {
        count = 0;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 ||
            value.GetArrayLength() > max) return false;
        foreach (var item in value.EnumerateArray())
        {
            if (ReadText(item) is null) return false;
            count++;
        }
        return true;
    }

    private static bool TryReadIndex(JsonElement item, int count, out int index)
    {
        index = -1;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty("index", out var num) &&
               num.ValueKind == JsonValueKind.Number && num.TryGetInt32(out index) && index >= 0 && index < count;
    }

    private static bool TryReadUsage(JsonElement body, out UsageTokens tokens)
    {
        tokens = UsageTokens.Unknown;
        if (!body.TryGetProperty("usage", out var usage)) return true;
        if (!HasOnlyFields(usage, "prompt_tokens", "total_tokens") ||
            !TryReadTokenCount(usage, "prompt_tokens", out var prompt) ||
            !TryReadTokenCount(usage, "total_tokens", out var total)) return false;
        tokens = new UsageTokens(prompt, null, null, null, null, total);
        return true;
    }

    private static bool TryReadTokenCount(JsonElement usage, string name, out long? count)
    {
        count = null;
        if (!usage.TryGetProperty(name, out var value)) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var parsed) || parsed < 0) return false;
        count = parsed;
        return true;
    }
}
