using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Core;

/// <summary>Persists the user's preferred order for models shown in Codex's picker.</summary>
public static class CodexModelSelectorOrder
{
    public const string SettingKey = "Codex.ModelSelectorOrder";

    public static string Serialize(IEnumerable<string> modelSlugs)
    {
        ArgumentNullException.ThrowIfNull(modelSlugs);
        var normalized = modelSlugs
            .Where(static slug => !string.IsNullOrWhiteSpace(slug))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return JsonSerializer.Serialize(normalized);
    }

    public static IReadOnlyList<string> Deserialize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }

        try
        {
            var slugs = JsonSerializer.Deserialize<string[]>(value);
            return slugs is null
                ? Array.Empty<string>()
                : Array.AsReadOnly(slugs
                    .Where(static slug => !string.IsNullOrWhiteSpace(slug))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray());
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Returns every available slug once, with saved slugs first.</summary>
    public static IReadOnlyList<string> ResolveOrder(IEnumerable<string> availableSlugs, string? serializedOrder)
    {
        ArgumentNullException.ThrowIfNull(availableSlugs);
        var available = availableSlugs
            .Where(static slug => !string.IsNullOrWhiteSpace(slug))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var known = available.ToHashSet(StringComparer.Ordinal);
        var result = new List<string>(available.Length);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slug in Deserialize(serializedOrder))
        {
            if (known.Contains(slug) && emitted.Add(slug))
            {
                result.Add(slug);
            }
        }
        foreach (var slug in available)
        {
            if (emitted.Add(slug))
            {
                result.Add(slug);
            }
        }
        return result;
    }

    /// <summary>
    /// Reorders a Codex catalog without changing each model's metadata. Slugs
    /// absent from the saved order retain their relative catalog position after
    /// the explicitly ordered rows. Stale saved slugs are ignored.
    /// </summary>
    public static string Apply(string catalogJson, string? serializedOrder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogJson);
        var preferred = Deserialize(serializedOrder);
        if (preferred.Count == 0)
        {
            return catalogJson;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(catalogJson);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The Codex model catalog is not valid JSON.", nameof(catalogJson), exception);
        }

        if (root is not JsonObject rootObject ||
            rootObject["models"] is not JsonArray models)
        {
            throw new ArgumentException("The Codex model catalog has no models array.", nameof(catalogJson));
        }

        var modelsBySlug = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var original = new List<JsonNode>(models.Count);
        foreach (var node in models)
        {
            if (node is not JsonObject model ||
                model["slug"] is not JsonValue slugValue ||
                !slugValue.TryGetValue<string>(out var slug) ||
                string.IsNullOrWhiteSpace(slug))
            {
                throw new ArgumentException("The Codex model catalog contains a model without a valid slug.", nameof(catalogJson));
            }

            if (!modelsBySlug.TryAdd(slug, model))
            {
                throw new ArgumentException("The Codex model catalog contains duplicate model slugs.", nameof(catalogJson));
            }
            original.Add(model);
        }

        var orderedSlugs = ResolveOrder(original.Select(static model => model!["slug"]!.GetValue<string>()), serializedOrder);
        var ordered = orderedSlugs.Select(slug => modelsBySlug[slug]).ToArray();

        for (var index = 0; index < ordered.Length; index++)
        {
            ((JsonObject)ordered[index])["priority"] = index;
        }
        models.Clear();
        foreach (var model in ordered)
        {
            models.Add(model);
        }

        return rootObject.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
}
