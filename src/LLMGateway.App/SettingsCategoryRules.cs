namespace LLMGateway.App;

public static class SettingsCategoryRules
{
    public const string AppearanceCategory = "appearance";
    public const string WindowCategory = "window";
    public const string MemorySyncCategory = "memory-sync";
    public const string SidebarCategory = "sidebar";
    public const string DiagnosticsCategory = "diagnostics";

    public static IReadOnlyList<(string Key, string Label)> Categories { get; } =
    [
        (AppearanceCategory, "外观"),
        (WindowCategory, "窗口与启动"),
        (MemorySyncCategory, "记忆与同步"),
        (SidebarCategory, "侧边栏"),
        (DiagnosticsCategory, "诊断")
    ];

    public static string NormalizeCategory(string? key) => key switch
    {
        AppearanceCategory or WindowCategory or MemorySyncCategory or SidebarCategory or DiagnosticsCategory => key,
        _ => AppearanceCategory
    };

    public static bool IsAppearancePreviewVisible(
        bool windowVisible,
        string? currentSectionTag,
        string? selectedCategory)
        => windowVisible &&
           string.Equals(currentSectionTag, "settings", StringComparison.Ordinal) &&
           string.Equals(NormalizeCategory(selectedCategory), AppearanceCategory, StringComparison.Ordinal);
}
