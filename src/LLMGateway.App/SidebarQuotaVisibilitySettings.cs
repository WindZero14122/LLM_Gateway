namespace LLMGateway.App;

internal sealed record SidebarQuotaVisibilitySettings(
    bool ShowOpenAiOAuth,
    bool ShowGoogleOAuth)
{
    internal const string OpenAiOAuthSettingKey = "Inspiration.ShowOpenAiOAuthQuota";
    internal const string GoogleOAuthSettingKey = "Inspiration.ShowGoogleOAuthQuota";

    internal static SidebarQuotaVisibilitySettings AllVisible { get; } = new(true, true);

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

internal readonly record struct SidebarQuotaVisibilityEdits(bool? OpenAi = null, bool? Google = null)
{
    internal bool HasChanges => OpenAi.HasValue || Google.HasValue;

    internal SidebarQuotaVisibilityEdits Then(SidebarQuotaVisibilityEdits newer)
        => new(newer.OpenAi ?? OpenAi, newer.Google ?? Google);

    internal SidebarQuotaVisibilitySettings ApplyTo(SidebarQuotaVisibilitySettings saved)
        => new(OpenAi ?? saved.ShowOpenAiOAuth, Google ?? saved.ShowGoogleOAuth);

    internal Dictionary<string, string> ToStoredChanges()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (OpenAi is { } openAi)
            values[SidebarQuotaVisibilitySettings.OpenAiOAuthSettingKey] = openAi ? "true" : "false";
        if (Google is { } google)
            values[SidebarQuotaVisibilitySettings.GoogleOAuthSettingKey] = google ? "true" : "false";
        return values;
    }
}
