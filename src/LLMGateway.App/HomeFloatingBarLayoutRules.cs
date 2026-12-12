namespace LLMGateway.App;

public static class HomeFloatingBarLayoutRules
{
    public const double CompactFloatingBarWidthThreshold = 460.0;
    public const double StackedFloatingBarWidthThreshold = 380.0;

    public static double ComputeBottomClearance(
        double baseBottomMargin,
        double barHeight,
        double barBottomMargin,
        double extraSpacing = 24.0)
    {
        var safeBase = double.IsFinite(baseBottomMargin) && baseBottomMargin > 0 ? baseBottomMargin : 0.0;
        var safeHeight = double.IsFinite(barHeight) && barHeight > 0 ? barHeight : 72.0;
        var safeBarBottom = double.IsFinite(barBottomMargin) && barBottomMargin > 0 ? barBottomMargin : 0.0;
        var safeExtra = double.IsFinite(extraSpacing) && extraSpacing > 0 ? extraSpacing : 0.0;

        return Math.Max(safeBase, Math.Ceiling(safeHeight + safeBarBottom + safeExtra));
    }

    public static bool ShouldUseCompactFloatingBar(double availableWidth)
        => double.IsFinite(availableWidth) && availableWidth > 0 && availableWidth < CompactFloatingBarWidthThreshold;

    public static bool ShouldStackFloatingBarGroups(double availableWidth)
        => double.IsFinite(availableWidth) && availableWidth > 0 && availableWidth < StackedFloatingBarWidthThreshold;
}
