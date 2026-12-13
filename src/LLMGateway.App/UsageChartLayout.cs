namespace LLMGateway.App;

internal static class UsageChartLayout
{
    internal const int WeekdayLabelWidth = 20;
    internal const int DaySize = 12;
    internal const int WeekPitch = DaySize + 2;
    internal const int Gap = 14;

    // A leap year starting on Sunday needs 54 columns when weeks start on Monday.
    // Keep the split stable across year changes and leave room for all seven default bars.
    internal const int CalendarWidth = WeekdayLabelWidth + 54 * WeekPitch;
    private const int DefaultBars = 7;
    private const int MinimumSlot = 34;

    internal static bool FitsSideBySide(double width)
        => double.IsFinite(width) && width >= CalendarWidth + Gap + DefaultBars * MinimumSlot;

    internal static double TrendSlot(double viewport)
        => double.IsFinite(viewport)
            ? Math.Clamp(Math.Floor(viewport / DefaultBars), MinimumSlot, 52)
            : MinimumSlot;
}
