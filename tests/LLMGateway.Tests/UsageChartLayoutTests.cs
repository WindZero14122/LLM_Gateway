using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class UsageChartLayoutTests
{
    [Theory]
    [InlineData(377, false)]
    [InlineData(957, false)]
    [InlineData(1027.5, false)]
    [InlineData(1028, true)]
    [InlineData(1037, true)]
    [InlineData(1120, true)]
    public void Overview_reserves_a_full_calendar_and_seven_legible_bars(double width, bool expected)
    {
        Assert.Equal(expected, UsageChartLayout.FitsSideBySide(width));
        double available = expected ? width - UsageChartLayout.CalendarWidth - UsageChartLayout.Gap : width;
        var slot = UsageChartLayout.TrendSlot(available);
        Assert.InRange(slot, 34, 52);
        Assert.True(7 * slot <= available);
    }

    [Fact]
    public void Leap_year_with_a_leading_sunday_fits_without_scroll()
    {
        var jan = new DateOnly(2012, 1, 1);
        var dec = new DateOnly(2012, 12, 31);
        var weeks = (dec.DayNumber - jan.AddDays(-6).DayNumber) / 7 + 1;
        Assert.Equal(54, weeks);
        Assert.True(UsageChartLayout.DaySize >= 12);
        Assert.True(UsageChartLayout.WeekPitch - UsageChartLayout.DaySize >= 2);
        Assert.Equal(UsageChartLayout.CalendarWidth, UsageChartLayout.WeekdayLabelWidth + weeks * UsageChartLayout.WeekPitch);
    }

    [Fact]
    public void Resize_does_not_collapse_bars_or_shrink_long_ranges_to_fit()
    {
        Assert.Equal(34, UsageChartLayout.TrendSlot(0));
        Assert.Equal(35, UsageChartLayout.TrendSlot(247));
        Assert.Equal(52, UsageChartLayout.TrendSlot(700));
        Assert.True(30 * UsageChartLayout.TrendSlot(247) > 247);
    }
}
