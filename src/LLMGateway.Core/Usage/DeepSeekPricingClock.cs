namespace LLMGateway.Core.Usage;

public sealed record DeepSeekPricingPeriod(
    DateTimeOffset BeijingTime,
    bool? IsPeak,
    DateTimeOffset? NextTransition);

/// <summary>DeepSeek weekday peak windows in Beijing time (UTC+8).</summary>
public static class DeepSeekPricingClock
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private const int FirstKnownYear = 2026;
    private const int LastKnownYear = 2027;
    private static readonly int[] TransitionHours = [9, 12, 14, 18];
    // 2026 holiday intervals are inclusive, from the State Council Office notice:
    // https://www.beijing.gov.cn/zhengce/zhengcefagui/202511/t20251104_4258873.html
    // DeepSeek states weekends are always off-peak, including adjusted work Saturdays:
    // https://api-docs.deepseek.com/zh-cn/quick_start/pricing/
    // 2027: https://www.forestry.gov.cn/lyj/1/szxx/20261105/695102.html
    private static readonly HashSet<DateOnly> Holidays =
    [
        new(2026, 1, 1), new(2026, 1, 2), new(2026, 1, 3),
        new(2026, 2, 15), new(2026, 2, 16), new(2026, 2, 17), new(2026, 2, 18),
        new(2026, 2, 19), new(2026, 2, 20), new(2026, 2, 21), new(2026, 2, 22), new(2026, 2, 23),
        new(2026, 4, 4), new(2026, 4, 5), new(2026, 4, 6),
        new(2026, 5, 1), new(2026, 5, 2), new(2026, 5, 3), new(2026, 5, 4), new(2026, 5, 5),
        new(2026, 6, 19), new(2026, 6, 20), new(2026, 6, 21),
        new(2026, 9, 25), new(2026, 9, 26), new(2026, 9, 27),
        new(2026, 10, 1), new(2026, 10, 2), new(2026, 10, 3), new(2026, 10, 4),
        new(2026, 10, 5), new(2026, 10, 6), new(2026, 10, 7),
        new(2027, 1, 1), new(2027, 1, 2), new(2027, 1, 3),
        new(2027, 2, 5), new(2027, 2, 6), new(2027, 2, 7), new(2027, 2, 8), new(2027, 2, 9),
        new(2027, 2, 10), new(2027, 2, 11), new(2027, 2, 12), new(2027, 2, 13),
        new(2027, 4, 3), new(2027, 4, 4), new(2027, 4, 5),
        new(2027, 5, 1), new(2027, 5, 2), new(2027, 5, 3), new(2027, 5, 4), new(2027, 5, 5),
        new(2027, 6, 9), new(2027, 9, 15),
        new(2027, 10, 1), new(2027, 10, 2), new(2027, 10, 3), new(2027, 10, 4),
        new(2027, 10, 5), new(2027, 10, 6), new(2027, 10, 7)
    ];

    public static DeepSeekPricingPeriod GetStatus(DateTimeOffset now)
    {
        var beijingNow = now.ToOffset(BeijingOffset);
        if (beijingNow.Year is < FirstKnownYear or > LastKnownYear)
        {
            return new DeepSeekPricingPeriod(beijingNow, null, null);
        }

        var isPeak = IsPeakAt(beijingNow);
        var local = DateTime.SpecifyKind(beijingNow.DateTime, DateTimeKind.Unspecified);
        var lastKnownDate = new DateOnly(LastKnownYear, 12, 31);
        for (var date = DateOnly.FromDateTime(local); date <= lastKnownDate; date = date.AddDays(1))
        {
            foreach (var hour in TransitionHours)
            {
                var candidateLocal = date.ToDateTime(new TimeOnly(hour, 0));
                if (candidateLocal <= local)
                {
                    continue;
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
        if (Holidays.Contains(date)
            || beijingTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        var time = beijingTime.TimeOfDay;
        return time >= TimeSpan.FromHours(9) && time < TimeSpan.FromHours(12)
            || time >= TimeSpan.FromHours(14) && time < TimeSpan.FromHours(18);
    }
}
