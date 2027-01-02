namespace LLMGateway.Core.Sync;

public static class SyncScopePolicy
{
    public const string InspirationPriorityOpenAiSecretKey = "secret/inspiration/priority-decision/openai";
    public const string InspirationPriorityTypeSafeSecretKey = "secret/inspiration/priority-decision/typesafe";

    private static readonly HashSet<string> AllowedSettings = new(StringComparer.Ordinal)
    {
        "Nav.ItemOrder",
        "Search.Strategy",
        "Mcp.VisionModel",
        ReasoningDefaults.VisionSettingKey,
        ReasoningDefaults.ReviewSettingKey,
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
        "Video.ModelProfiles",
        ModelNameBeautificationSettings.SettingKey
    };

    public static bool IsAllowedSetting(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return AllowedSettings.Contains(key.Trim());
    }

    public static IReadOnlyList<string> AllowedSettingKeys => AllowedSettings.ToArray();

    public static string ValidateSpaceId(string spaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spaceId);
        var normalized = spaceId.Trim();
        if (normalized.Length > 128 || normalized is "." or ".." ||
            normalized.Any(static ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
        {
            throw new ArgumentException("同步空间名称只能包含英文字母、数字、点、短横线和下划线，且不能是路径段。", nameof(spaceId));
        }
        return normalized;
    }
}
