namespace LLMGateway.App;

internal static class ConnectionsNavigationState
{
    internal const string McpTab = "mcp";
    internal const string CodexTab = "codex";
    internal const string DshTab = "dsh";
    internal const string GeminiTab = "gemini";
    internal const string TodoTab = "todo";

    internal static readonly IReadOnlyList<string> OrderedTabTags =
    [
        McpTab,
        CodexTab,
        DshTab,
        GeminiTab,
        TodoTab
    ];

    internal static string NormalizeTab(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return McpTab;

        return tag.Trim().ToLowerInvariant() switch
        {
            CodexTab => CodexTab,
            DshTab => DshTab,
            GeminiTab => GeminiTab,
            TodoTab => TodoTab,
            _ => McpTab
        };
    }

    internal static bool IsGroupVisible(bool sectionVisible, string activeTab, string groupTag)
        => sectionVisible && string.Equals(NormalizeTab(activeTab), groupTag, StringComparison.Ordinal);
}
