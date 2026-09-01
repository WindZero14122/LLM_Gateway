namespace LLMGateway.Core;

/// <summary>Validation and suggestions for user-facing race model IDs.</summary>
public static class RacePoolIdRules
{
    public const string DefaultPublicModelId = "auto-fast-model";

    /// <summary>
    /// Returns the default ID when it is free, otherwise the first available
    /// numbered variant. Comparison is case-insensitive to match gateway routing.
    /// </summary>
    public static string SuggestPublicModelId(IEnumerable<string> existingIds)
    {
        ArgumentNullException.ThrowIfNull(existingIds);
        var used = existingIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (used.Add(DefaultPublicModelId))
        {
            return DefaultPublicModelId;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{DefaultPublicModelId}-{suffix}";
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Checks whether an ID is already used by another exposed model.</summary>
    public static bool IsUsedByAnother(
        string publicModelId,
        IEnumerable<(string Id, string PublicModelId)> exposedModels,
        string? currentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicModelId);
        ArgumentNullException.ThrowIfNull(exposedModels);
        return exposedModels.Any(model =>
            !string.Equals(model.Id, currentId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(model.PublicModelId, publicModelId.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
