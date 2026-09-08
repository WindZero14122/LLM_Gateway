namespace LLMGateway.Core.Quota;

/// <summary>
/// 供应商「限额参考」的周期窗口计算。窗口边界在 UTC 中表达；
/// 用户在 UI 编辑的日期时间按系统本地时间解释（时区不出现在 UI 上）。
/// </summary>
public static class ProviderQuotaWindowCalculator
{
    /// <summary>固定 5 小时 / 周限额的周期长度；月限额按自然月日期循环，不使用固定时长。</summary>
    public static TimeSpan GetPeriod(ProviderQuotaPeriodKind kind) => kind switch
    {
        ProviderQuotaPeriodKind.FiveHours => TimeSpan.FromHours(5),
        ProviderQuotaPeriodKind.Weekly => TimeSpan.FromDays(7),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "月限额使用自然月锚点，没有固定时长。")
    };

    /// <summary>计算包含 <paramref name="nowUtc"/> 的固定周期窗口。<see cref="ProviderQuotaWindow.ToUtc"/> 恒为当前时刻。</summary>
    public static ProviderQuotaWindow GetWindow(ProviderQuotaPlan plan, ProviderQuotaPeriodKind kind, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return kind == ProviderQuotaPeriodKind.Monthly
            ? GetFixedMonthlyWindow(plan, nowUtc)
            : GetFixedLengthWindow(plan, kind, nowUtc);
    }

    /// <summary>
    /// 校准起点是否生效：起点不晚于当前时刻，且当前窗口正是由它锚定的那个周期
    /// （周期重置后起点落在窗口之外，初始额度自动失效）。
    /// </summary>
    public static bool IsBaselineActive(ProviderQuotaPlan plan, ProviderQuotaWindow window, DateTimeOffset nowUtc)
        => plan.Baseline is { } baseline
            && baseline.EffectiveCalibratedAtUtc >= window.FromUtc
            && baseline.EffectiveCalibratedAtUtc <= nowUtc;

    private static ProviderQuotaWindow GetFixedLengthWindow(ProviderQuotaPlan plan, ProviderQuotaPeriodKind kind, DateTimeOffset nowUtc)
    {
        // 校准起点兼任周期锚点：未校准时用 Unix 纪元兜底，任何时刻都有确定窗口。
        var anchor = plan.Baseline?.StartedAtUtc ?? DateTimeOffset.UnixEpoch;
        var period = GetPeriod(kind);
        var steps = FloorDiv(nowUtc.UtcTicks - anchor.UtcTicks, period.Ticks);
        var start = anchor + TimeSpan.FromTicks(steps * period.Ticks);
        return new(start, nowUtc, start + period);
    }

    private static ProviderQuotaWindow GetFixedMonthlyWindow(ProviderQuotaPlan plan, DateTimeOffset nowUtc)
    {
        var localNow = ProviderQuotaTime.ToLocal(nowUtc);
        // 未校准的月限额按自然月（每月 1 日 00:00）循环；校准后按校准日的「日 + 时刻」循环。
        var (anchorDay, anchorTime) = plan.Baseline is { } baseline
            ? (ProviderQuotaTime.ToLocal(baseline.StartedAtUtc).Day, ProviderQuotaTime.ToLocal(baseline.StartedAtUtc).TimeOfDay)
            : (1, TimeSpan.Zero);

        var startLocal = AnchorInMonth(localNow.Year, localNow.Month, anchorDay, anchorTime);
        if (startLocal > localNow)
        {
            var (previousYear, previousMonth) = localNow.Month == 1
                ? (localNow.Year - 1, 12)
                : (localNow.Year, localNow.Month - 1);
            startLocal = AnchorInMonth(previousYear, previousMonth, anchorDay, anchorTime);
        }

        var (nextYear, nextMonth) = startLocal.Month == 12
            ? (startLocal.Year + 1, 1)
            : (startLocal.Year, startLocal.Month + 1);
        var nextLocal = AnchorInMonth(nextYear, nextMonth, anchorDay, anchorTime);
        return new(ProviderQuotaTime.ToUtc(startLocal), nowUtc, ProviderQuotaTime.ToUtc(nextLocal));
    }

    /// <summary>把「几号 + 时刻」落到指定月份；日期超出当月天数时收敛到当月最后一天（如 31 日 → 2 月 28/29 日）。</summary>
    private static DateTime AnchorInMonth(int year, int month, int day, TimeSpan timeOfDay)
    {
        var clampedDay = Math.Min(day, DateTime.DaysInMonth(year, month));
        var date = new DateTime(year, month, clampedDay);
        return date + timeOfDay;
    }

    /// <summary>向负无穷取整的除法：C# 整数除法向零截断，负数步数必须用 floor 才能得到正确的上一窗口。</summary>
    private static long FloorDiv(long value, long divisor)
    {
        var quotient = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
        {
            quotient--;
        }

        return quotient;
    }
}

/// <summary>一个固定周期统计窗口。<see cref="NextResetUtc"/> 为下一次周期重置时刻。</summary>
public sealed record ProviderQuotaWindow(DateTimeOffset FromUtc, DateTimeOffset ToUtc, DateTimeOffset? NextResetUtc);

/// <summary>本地墙上时间与 UTC 的转换。UI 与窗口计算统一使用系统本地时区，时区本身不进入 UI。</summary>
public static class ProviderQuotaTime
{
    public static DateTimeOffset ToUtc(DateTime localWallTime)
    {
        var unspecified = DateTime.SpecifyKind(localWallTime, DateTimeKind.Unspecified);
        try
        {
            return TimeZoneInfo.ConvertTimeToUtc(unspecified, TimeZoneInfo.Local);
        }
        catch (ArgumentException)
        {
            // 夏令时空档等无效本地时间：按标准时区偏移兜底，保证窗口边界始终确定。
            return new DateTimeOffset(localWallTime.Ticks, TimeZoneInfo.Local.BaseUtcOffset);
        }
    }

    public static DateTime ToLocal(DateTimeOffset utc) => TimeZoneInfo.ConvertTimeFromUtc(utc.UtcDateTime, TimeZoneInfo.Local);
}
