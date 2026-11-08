namespace LLMGateway.Core.Sync;

public static class SyncScopePolicy
{
    private static readonly HashSet<string> AllowedSettings = new(StringComparer.Ordinal)
    {
        "Nav.ItemOrder",
        "Search.Strategy",
        "Mcp.VisionModel",
        "Inspiration.ReviewModel",
        "Codex.PortableContextEnabled",
        "Codex.SessionTitlePrefixEnabled",
        "Codex.UnifiedContextWindowEnabled",
        "Codex.UnifiedContextWindowTokens",
        "Inspiration.PriorityDecision",
        "Video.AnalysisModel",
        "Video.MaxInlineBytes",
        "Video.MaxConcurrentRequests",
        "Video.TimeoutSeconds",
        "Video.ModelProfiles"
    };

    public static bool IsAllowedSetting(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return AllowedSettings.Contains(key.Trim());
    }

    public static IReadOnlyList<string> AllowedSettingKeys => AllowedSettings.ToArray();
}
