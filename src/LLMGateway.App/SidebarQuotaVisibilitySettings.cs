namespace LLMGateway.App;

internal sealed record SidebarQuotaVisibilitySettings(
    bool ShowOpenAiOAuth,
    bool ShowGoogleOAuth)
{
    internal const string OpenAiOAuthSettingKey = "Inspiration.ShowOpenAiOAuthQuota";
    internal const string GoogleOAuthSettingKey = "Inspiration.ShowGoogleOAuthQuota";

    internal static SidebarQuotaVisibilitySettings AllVisible { get; } = new(true, true);

    internal static bool CanAcceptInput(bool loaded, bool saveRunning) => loaded && !saveRunning;

    internal static SidebarQuotaVisibilitySettings FromStoredValues(string? openAiValue, string? googleValue)
        => new(!IsExplicitFalse(openAiValue), !IsExplicitFalse(googleValue));

    internal bool IsVisible(SidebarQuotaProviderKind kind)
        => kind switch
        {
            SidebarQuotaProviderKind.Codex => ShowOpenAiOAuth,
            SidebarQuotaProviderKind.Antigravity => ShowGoogleOAuth,
            _ => false
        };

    internal static IReadOnlyList<SidebarQuotaProvider> VisibleProviders(
        IEnumerable<SidebarQuotaProvider> providers,
        SidebarQuotaVisibilitySettings visibility)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(visibility);
        return providers.Where(provider => visibility.IsVisible(provider.Kind)).ToArray();
    }

    private static bool IsExplicitFalse(string? value)
        => string.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
}
