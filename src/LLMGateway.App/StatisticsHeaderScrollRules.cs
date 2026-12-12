namespace LLMGateway.App;

public static class StatisticsHeaderScrollRules
{
    public const double CollapseThresholdDip = 16.0;
    public const double RestoreThresholdDip = 2.0;
    public const double MinimumHeadroomBufferDip = 16.0;

    public static bool ComputeNextCollapsed(
        bool currentlyCollapsed,
        double verticalOffset,
        double scrollableHeight,
        double expandedTitleHeight)
    {
        var safeOffset = double.IsFinite(verticalOffset) && verticalOffset > 0 ? verticalOffset : 0.0;
        var safeScrollable = double.IsFinite(scrollableHeight) && scrollableHeight > 0 ? scrollableHeight : 0.0;
        var safeTitleHeight = double.IsFinite(expandedTitleHeight) && expandedTitleHeight > 0 ? expandedTitleHeight : 0.0;

        if (safeScrollable <= 0.5 || safeOffset <= RestoreThresholdDip)
        {
            return false;
        }

        if (currentlyCollapsed)
        {
            return true;
        }

        var requiredScrollableHeight = safeTitleHeight + MinimumHeadroomBufferDip;
        return safeOffset >= CollapseThresholdDip && safeScrollable >= requiredScrollableHeight;
    }

    public static string NormalizeTabKey(string? tabKey) => tabKey switch
    {
        "overview" or "race" or "search" or "logs" => tabKey,
        _ => "overview"
    };
}
