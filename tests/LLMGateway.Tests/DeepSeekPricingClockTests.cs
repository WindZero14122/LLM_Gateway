using LLMGateway.Core.Usage;

namespace LLMGateway.Tests;

public sealed class DeepSeekPricingClockTests
{
    private static DateTimeOffset Beijing(int year, int month, int day, int hour, int minute = 0)
        => new(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData(2026, 10, 12, 8, false)]
    [InlineData(2026, 10, 12, 9, true)]
    [InlineData(2026, 10, 12, 12, false)]
    [InlineData(2026, 10, 12, 14, true)]
    [InlineData(2026, 10, 12, 18, false)]
    [InlineData(2026, 10, 10, 10, false)]
    [InlineData(2026, 10, 5, 10, false)]
    [InlineData(2026, 10, 8, 10, true)]
    [InlineData(2026, 2, 16, 10, false)]
    [InlineData(2027, 1, 1, 10, false)]
    [InlineData(2027, 1, 4, 10, true)]
    [InlineData(2027, 2, 12, 10, false)]
    [InlineData(2027, 2, 14, 10, false)]
    [InlineData(2027, 4, 5, 10, false)]
    [InlineData(2027, 5, 5, 10, false)]
    [InlineData(2027, 6, 9, 10, false)]
    [InlineData(2027, 9, 15, 10, false)]
    [InlineData(2027, 10, 7, 10, false)]
    [InlineData(2027, 10, 8, 10, true)]
    public void Status_applies_peak_hours_weekends_and_known_holidays(
        int year, int month, int day, int hour, bool expectedPeak)
    {
        var status = DeepSeekPricingClock.GetStatus(Beijing(year, month, day, hour));

        Assert.Equal(expectedPeak, status.IsPeak);
        Assert.Equal(Beijing(year, month, day, hour), status.BeijingTime);
    }

    [Fact]
    public void Next_transition_skips_lunch_and_weekend_to_the_next_real_state_change()
    {
        var lunchEnd = DeepSeekPricingClock.GetStatus(Beijing(2026, 10, 12, 11, 30));
        var afterLunch = DeepSeekPricingClock.GetStatus(Beijing(2026, 10, 12, 12));
        var beforeWeekend = DeepSeekPricingClock.GetStatus(Beijing(2026, 10, 9, 18, 30));

        Assert.Equal(Beijing(2026, 10, 12, 12), lunchEnd.NextTransition);
        Assert.Equal(Beijing(2026, 10, 12, 14), afterLunch.NextTransition);
        Assert.Equal(Beijing(2026, 10, 12, 9), beforeWeekend.NextTransition);
    }

    [Fact]
    public void Holiday_transitions_resume_at_the_first_non_holiday_peak_period()
    {
        var beforeNationalHoliday = DeepSeekPricingClock.GetStatus(Beijing(2026, 9, 30, 18, 30));
        var holidayMorning = DeepSeekPricingClock.GetStatus(Beijing(2026, 10, 1, 8));

        Assert.Equal(Beijing(2026, 10, 8, 9), beforeNationalHoliday.NextTransition);
        Assert.Equal(Beijing(2026, 10, 8, 9), holidayMorning.NextTransition);
    }

    [Fact]
    public void Spring_festival_transition_scan_reaches_first_peak_after_nine_day_holiday()
    {
        var status = DeepSeekPricingClock.GetStatus(Beijing(2026, 2, 15, 10));

        Assert.False(status.IsPeak);
        Assert.Equal(Beijing(2026, 2, 24, 9), status.NextTransition);
    }

    [Fact]
    public void Unknown_year_does_not_claim_a_peak_status_or_next_transition()
    {
        var status = DeepSeekPricingClock.GetStatus(Beijing(2028, 1, 4, 10));

        Assert.Null(status.IsPeak);
        Assert.Null(status.NextTransition);
    }

    [Fact]
    public void Countdown_crosses_into_the_next_known_year()
    {
        var status = DeepSeekPricingClock.GetStatus(Beijing(2026, 12, 31, 18, 30));

        Assert.False(status.IsPeak);
        Assert.Equal(Beijing(2027, 1, 4, 9), status.NextTransition);
    }

    [Fact]
    public void Known_period_keeps_its_status_but_does_not_predict_unknown_year()
    {
        var status = DeepSeekPricingClock.GetStatus(Beijing(2027, 12, 31, 18, 30));

        Assert.False(status.IsPeak);
        Assert.Null(status.NextTransition);
    }
}
