using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Core;

/// <summary>Creates safe Codex catalog slugs for public model IDs used in HTTP headers.</summary>
public static class CodexModelIdAlias
{
    private const string Prefix = "llmgw_codex_";
    private const string HashMarker = "sha256_";
    private const int MaximumRoutingHintModelLength = 256;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The same identity must be used by discovery and subagent configuration.</summary>
    public static string ToCatalogSlug(string publicModelId, string? stableId) =>
        string.IsNullOrWhiteSpace(stableId) ? ToSlug(publicModelId) : ToStableSlug(stableId);

    /// <summary>Resolves a current slug or an unambiguous legacy public ID against the actual catalog.</summary>
    public static string? ResolveCatalogSlug(string selectedModel, string catalogJson)
    {
        using var document = JsonDocument.Parse(catalogJson);
        if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            return null;

        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in models.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object ||
                !model.TryGetProperty("slug", out var slugNode) || slugNode.ValueKind != JsonValueKind.String ||
                slugNode.GetString() is not { Length: > 0 } slug)
                continue;
            // A real slug always takes precedence over another row's display name.
            if (string.Equals(slug, selectedModel, StringComparison.Ordinal))
                return slug;
            if (model.TryGetProperty("public_model_id", out var publicNode) && publicNode.ValueKind == JsonValueKind.String &&
                publicNode.GetString() is { } publicId && !string.IsNullOrWhiteSpace(publicId) &&
                string.Equals(publicId, selectedModel, StringComparison.Ordinal))
                aliases.Add(slug);
            if (model.TryGetProperty("display_name", out var displayNode) && displayNode.ValueKind == JsonValueKind.String &&
                displayNode.GetString() is { } display && !string.IsNullOrWhiteSpace(display) &&
                (string.Equals(display, selectedModel, StringComparison.Ordinal) ||
                 string.Equals(ToSlug(display), selectedModel, StringComparison.Ordinal)))
                aliases.Add(slug);
        }
        return aliases.Count == 1 ? aliases.Single() : null;
    }

    /// <summary>
    /// Keeps already-safe public IDs unchanged. IDs that cannot be represented
    /// in Codex's ASCII routing header receive a deterministic ASCII-only slug.
    /// </summary>
    public static string ToSlug(string publicModelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicModelId);

        if (IsSafeRoutingHintModel(publicModelId))
        {
            return publicModelId;
        }

        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(publicModelId))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var alias = Prefix + encoded;
        if (alias.Length <= MaximumRoutingHintModelLength)
        {
            return alias;
        }

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(publicModelId))).ToLowerInvariant();
        return Prefix + HashMarker + digest;
    }

    public const string StableIdPrefix = "llmgw_id_";

    /// <summary>
    /// Generates a stable ASCII-safe slug derived directly from the model's persistent ID.
    /// </summary>
    public static string ToStableSlug(string stableId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stableId);
        return StableIdPrefix + stableId.Trim().ToLowerInvariant().Replace(' ', '-').Replace('/', '-');
    }

    /// <summary>Checks whether a slug is formatted as a stable-ID alias.</summary>
    public static bool IsStableSlug(string slug)
        => slug.StartsWith(StableIdPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Extracts the stable ID from a stable-ID slug.</summary>
    public static bool TryExtractStableId(string slug, out string stableId)
    {
        stableId = string.Empty;
        if (string.IsNullOrWhiteSpace(slug) || !IsStableSlug(slug))
        {
            return false;
        }

        stableId = slug[StableIdPrefix.Length..].Trim();
        return !string.IsNullOrEmpty(stableId);
    }

    public static bool IsHashedSlug(string slug)
        => slug.StartsWith(Prefix + HashMarker, StringComparison.Ordinal);

    /// <summary>Decodes an encoded Codex slug. Hashed slugs are resolved by GatewayCatalog.</summary>
    public static bool TryDecode(string slug, out string publicModelId)
    {
        publicModelId = string.Empty;
        if (string.IsNullOrEmpty(slug) ||
            !slug.StartsWith(Prefix, StringComparison.Ordinal) ||
            IsHashedSlug(slug))
        {
            return false;
        }

        var encoded = slug[Prefix.Length..];
        if (encoded.Length == 0 || encoded.Any(static character =>
                !(character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')))
        {
            return false;
        }

        try
        {
            var base64 = encoded.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            var decoded = StrictUtf8.GetString(Convert.FromBase64String(base64));
            if (string.IsNullOrWhiteSpace(decoded) || !string.Equals(ToSlug(decoded), slug, StringComparison.Ordinal))
            {
                return false;
            }

            publicModelId = decoded;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsSafeRoutingHintModel(string value)
    {
        if (value.Length is 0 or > MaximumRoutingHintModelLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is < (char)0x21 or > (char)0x7e or ';' or '=')
            {
                return false;
            }
        }

        return true;
    }
}
