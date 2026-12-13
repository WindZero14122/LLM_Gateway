namespace LLMGateway.App;

public static class ModelCardInteractionRules
{
    public const long DragTapSuppressionWindowMs = 400;
    public const double StackedActionRowWidthThreshold = 250.0;

    private static readonly HashSet<string> AdditionalBlockedControlNames = new(StringComparer.Ordinal)
    {
        "Slider",
        "ScrollBar",
        "SelectorBar",
        "CheckBox",
        "RadioButton"
    };

    public static bool ShouldSuppressTapAfterDrag(bool isDragInProgress, long nowTickMs, long lastDragEndTickMs)
    {
        if (isDragInProgress)
        {
            return true;
        }

        if (lastDragEndTickMs <= 0)
        {
            return false;
        }

        var elapsed = nowTickMs - lastDragEndTickMs;
        return elapsed is >= 0 and < DragTapSuppressionWindowMs;
    }

    public static bool ShouldBlockCardActivation(
        IEnumerable<string?> ancestorTypeNames,
        bool hasActiveTextSelection,
        bool isToggleContainerHit,
        bool isDragInProgress,
        long nowTickMs,
        long lastDragEndTickMs)
    {
        ArgumentNullException.ThrowIfNull(ancestorTypeNames);

        if (hasActiveTextSelection ||
            isToggleContainerHit ||
            ShouldSuppressTapAfterDrag(isDragInProgress, nowTickMs, lastDragEndTickMs))
        {
            return true;
        }

        var materialized = ancestorTypeNames as ICollection<string?> ?? ancestorTypeNames.ToArray();
        if (CardInteractiveRules.ShouldBlockCardTap(materialized))
        {
            return true;
        }

        return materialized.Any(static typeName =>
            !string.IsNullOrWhiteSpace(typeName) && AdditionalBlockedControlNames.Contains(typeName));
    }

    public static bool ShouldStackCardActionRow(double availableWidth, bool hasFastMode = false)
        => double.IsFinite(availableWidth) && availableWidth > 0 && availableWidth < (hasFastMode ? 292.0 : StackedActionRowWidthThreshold);

    public static string BuildCardAccessibleName(string displayName, string stateText)
        => $"编辑模型 {displayName}，{stateText}";
}
