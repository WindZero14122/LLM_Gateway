namespace LLMGateway.App;

internal enum SidebarBrowserToolbarActionsMode
{
    SingleColumn = 0,
    CompactTwoColumn = 1
}

internal static class SidebarBrowserToolbarLayoutPolicy
{
    // Estimated single-column toolbar height is ~430 DIP (~468 DIP when FindBar is open).
    internal const double CompactLayoutThresholdHeightDip = 468.0;
    internal const double FindBarExtraHeightDip = 40.0;
    internal const double StopProgressButtonExtraHeightDip = 36.0;

    internal static SidebarBrowserToolbarActionsMode ResolveActionsLayoutMode(
        double availableBrowserHeightDip,
        bool isFindBarVisible,
        bool isStopProgressVisible)
    {
        if (!double.IsFinite(availableBrowserHeightDip) || availableBrowserHeightDip <= 0)
            return SidebarBrowserToolbarActionsMode.SingleColumn;

        var requiredSingleColumnHeight = CompactLayoutThresholdHeightDip +
            (isFindBarVisible ? FindBarExtraHeightDip : 0.0) +
            (isStopProgressVisible ? StopProgressButtonExtraHeightDip : 0.0);

        return availableBrowserHeightDip < requiredSingleColumnHeight
            ? SidebarBrowserToolbarActionsMode.CompactTwoColumn
            : SidebarBrowserToolbarActionsMode.SingleColumn;
    }
}
