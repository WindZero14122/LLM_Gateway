namespace LLMGateway.Core.Usage;

public sealed record DeepSeekPricingPeriod(
    DateTimeOffset BeijingTime,
    bool? IsPeak,
    DateTimeOffset? NextTransition);

/// <summary>DeepSeek weekday peak windows in Beijing time (UTC+8).</summary>
public static class DeepSeekPricingClock
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    // 2026 holiday intervals are inclusive, from the State Council Office notice:
    // https://www.beijing.gov.cn/zhengce/zhengcefagui/202511/t20251104_4258873.html
    // DeepSeek states weekends are always off-peak, including adjusted work Saturdays:
    // https://api-docs.deepseek.com/zh-cn/quick_start/pricing/
    private static readonly HashSet<DateOnly> Holidays2026 =
    [
        new(2026, 1, 1), new(2026, 1, 2), new(2026, 1, 3),
        new(2026, 2, 15), new(2026, 2, 16), new(2026, 2, 17), new(2026, 2, 18),
        new(2026, 2, 19), new(2026, 2, 20), new(2026, 2, 21), new(2026, 2, 22), new(2026, 2, 23),
        new(2026, 4, 4), new(2026, 4, 5), new(2026, 4, 6),
        new(2026, 5, 1), new(2026, 5, 2), new(2026, 5, 3), new(2026, 5, 4), new(2026, 5, 5),
        new(2026, 6, 19), new(2026, 6, 20), new(2026, 6, 21),
        new(2026, 9, 25), new(2026, 9, 26), new(2026, 9, 27),
        new(2026, 10, 1), new(2026, 10, 2), new(2026, 10, 3), new(2026, 10, 4),
        new(2026, 10, 5), new(2026, 10, 6), new(2026, 10, 7)
    ];

    public static DeepSeekPricingPeriod GetStatus(DateTimeOffset now)
    {
        var beijingNow = now.ToOffset(BeijingOffset);
        if (beijingNow.Year != 2026)
        {
            return new DeepSeekPricingPeriod(beijingNow, null, null);
        }

        var isPeak = IsPeakAt(beijingNow);
        var local = DateTime.SpecifyKind(beijingNow.DateTime, DateTimeKind.Unspecified);
        var daysToKnownYearEnd = new DateOnly(2026, 12, 31).DayNumber
            - DateOnly.FromDateTime(local).DayNumber;
        for (var dayOffset = 0; dayOffset <= daysToKnownYearEnd + 1; dayOffset++)
        {
            var date = DateOnly.FromDateTime(local.Date.AddDays(dayOffset));
            foreach (var time in new[] { TimeSpan.Zero, TimeSpan.FromHours(9), TimeSpan.FromHours(12), TimeSpan.FromHours(14), TimeSpan.FromHours(18) })
            {
                var candidateLocal = date.ToDateTime(TimeOnly.MinValue).Add(time);
                if (candidateLocal <= local)
                {
                    continue;
                }

                if (candidateLocal.Year != 2026)
                {
                    return new DeepSeekPricingPeriod(beijingNow, isPeak, null);
                }

                var candidate = new DateTimeOffset(candidateLocal, BeijingOffset);
                if (IsPeakAt(candidate) != isPeak)
                {
                    return new DeepSeekPricingPeriod(beijingNow, isPeak, candidate);
                }
            }
        }

        return new DeepSeekPricingPeriod(beijingNow, isPeak, null);
    }

    private static bool IsPeakAt(DateTimeOffset beijingTime)
    {
        var date = DateOnly.FromDateTime(beijingTime.DateTime);
        if (Holidays2026.Contains(date)
            || beijingTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        var time = beijingTime.TimeOfDay;
        return time >= TimeSpan.FromHours(9) && time < TimeSpan.FromHours(12)
            || time >= TimeSpan.FromHours(14) && time < TimeSpan.FromHours(18);
    }
}
