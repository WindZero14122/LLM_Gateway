using System.Text.Json;

namespace LLMGateway.Core;

public sealed record SpecialApiModelGrant(
    string LocalKeyId, string PublicModelId, string ProviderId, string ProviderModelId, string Operation);

/// <summary>Explicit opt-in for paid/submission-capable API routes, separate from general local-key authentication.</summary>
public static class SpecialApiModelGrants
{
    public const string SettingKey = "SpecialApi.AllowedModelGrants";
    public const string Embeddings = "embeddings";
    public const string Rerank = "rerank";
    public const string Transcriptions = "transcriptions";
    public const string Speech = "speech";
    public const string Images = "images";
    public const string Videos = "videos";
    private const int MaxGrants = 1000;
    private const int MaxJsonLength = 1024 * 1024;
    private static readonly JsonSerializerOptions WriteOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static bool IsKnownOperation(string? value)
        => value is Embeddings or Rerank or Transcriptions or Speech or Images or Videos;

    public static bool IsCanonicalId(string? value)
        => value is { Length: > 0 and <= 128 } && !value.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c));

    public static bool TryRead(string? json, out IReadOnlyList<SpecialApiModelGrant> grants)
    {
        grants = [];
        if (string.IsNullOrEmpty(json)) return true;
        if (json.Length > MaxJsonLength) return false;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > MaxGrants) return false;
            var entries = new List<SpecialApiModelGrant>(root.GetArrayLength());
            var selectors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in root.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) return false;
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in row.EnumerateObject())
                    if (!names.Add(field.Name) || field.Name is not ("localKeyId" or "publicModelId" or "providerId" or "providerModelId" or "operation") ||
                        field.Value.ValueKind != JsonValueKind.String) return false;
                if (names.Count != 5) return false;

                var key = row.GetProperty("localKeyId").GetString();
                var alias = row.GetProperty("publicModelId").GetString();
                var provider = row.GetProperty("providerId").GetString();
                var model = row.GetProperty("providerModelId").GetString();
                var operation = row.GetProperty("operation").GetString();
                if (!IsCanonicalId(key) || !IsCanonicalId(alias) || !IsCanonicalId(provider) ||
                    !IsCanonicalId(model) || !IsKnownOperation(operation) ||
                    !selectors.Add(string.Join('\0', key, alias, operation))) return false;
                entries.Add(new(key!, alias!, provider!, model!, operation!));
            }
            grants = entries.AsReadOnly();
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    public static string Serialize(IReadOnlyList<SpecialApiModelGrant> grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var json = JsonSerializer.Serialize(grants, WriteOptions);
        return TryRead(json, out _) ? json : throw new ArgumentException("Invalid or ambiguous API grants.", nameof(grants));
    }
}
