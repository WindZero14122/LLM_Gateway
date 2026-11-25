namespace LLMGateway.App;

internal static class SidebarQuotaRefreshRules
{
    internal static bool ShouldRequestRefresh(
        bool isActive,
        bool hasSource,
        bool hasLifetime,
        bool hasProviderCandidates,
        bool hasVisibleProviders) =>
        isActive && hasSource && hasLifetime && (!hasProviderCandidates || hasVisibleProviders);

    internal static bool ShouldApplyLoadedVisibility(
        int loadRevision,
        int currentRevision,
        bool saveRunning) => loadRevision == currentRevision && !saveRunning;

    internal static bool ShouldRefreshProvider(
        SidebarQuotaVisibilitySettings refreshVisibility,
        SidebarQuotaVisibilitySettings currentVisibility,
        SidebarQuotaProviderKind kind,
        bool isCurrent,
        bool hasCard) => refreshVisibility.IsVisible(kind) && currentVisibility.IsVisible(kind) && isCurrent && hasCard;

    internal static bool ShouldPendingAfterProviderCancel(
        bool canceledByVisibility,
        bool lifetimeCanceled) => canceledByVisibility && !lifetimeCanceled;

    internal static bool ShouldShowProviderFailure(
        bool isCurrent,
        bool tokenCanceled,
        bool lifetimeCanceled) => isCurrent && !tokenCanceled && !lifetimeCanceled;
}
