namespace LLMGateway.App;

internal static class MainNavigationOrder
{
    // Installation defaults before Statistics and Logs were combined. "inspiration"
    // may be absent on versions where the external sidebar already had a Home button.
    private static readonly string[] LegacyDefault =
    [
        "inspiration", "home", "providers", "racepools", "usage", "logs", "keys",
        "search", "connections", "skills", "project-memory", "settings", "about"
    ];

    public static string[] Resolve(string? persistedOrder, IReadOnlyList<string> defaultTags)
    {
        if (string.IsNullOrWhiteSpace(persistedOrder))
            return defaultTags.ToArray();

        var known = defaultTags.ToHashSet(StringComparer.Ordinal);
        var savedTags = persistedOrder
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(known.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Only a complete legacy-default sequence opts into the new default. A partial
        // custom layout keeps the saved relative order and gets missing items at the end.
        var legacyTags = LegacyDefault.Where(known.Contains).ToArray();
        if (savedTags.Length == defaultTags.Count && savedTags.SequenceEqual(legacyTags, StringComparer.Ordinal))
            return defaultTags.ToArray();

        return savedTags.Concat(defaultTags.Except(savedTags, StringComparer.Ordinal)).ToArray();
    }
}
