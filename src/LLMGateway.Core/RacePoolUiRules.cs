namespace LLMGateway.Core;

/// <summary>Small deterministic checks shared by the race-pool editor and its UI model tests.</summary>
public static class RacePoolUiRules
{
    public static bool TryGetPositiveWholeSeconds(double value, out int seconds)
    {
        seconds = 0;
        if (!double.IsFinite(value) || value < 1 || value > int.MaxValue || value != Math.Truncate(value))
            return false;
        seconds = (int)value;
        return true;
    }

    public static bool HasUniqueMemberIds(IEnumerable<IEnumerable<string>> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            ArgumentNullException.ThrowIfNull(group);
            foreach (var id in group)
            {
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Checks whether a provider model is selectable to be added to a race pool.
    /// Compatible with both standard API-Key providers and OAuth providers (e.g. OpenAI / CodexOAuth).
    /// </summary>
    public static bool IsSelectableForRacePool(
        bool modelEnabled,
        string modelId,
        IReadOnlySet<string> excludedMemberModelIds,
        bool providerEnabled,
        string providerId)
    {
        ArgumentNullException.ThrowIfNull(excludedMemberModelIds);
        if (!modelEnabled || excludedMemberModelIds.Contains(modelId))
            return false;

        if (!providerEnabled)
            return false;

        // Exclude retired SenseNova built-in cards
        if (string.Equals(providerId, "provider-builtin-sensenova", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(providerId, "provider-builtin-sensenova-legacy", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }
}