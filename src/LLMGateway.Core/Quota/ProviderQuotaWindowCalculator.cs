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

    /// <summary>计算包含 <paramref name="nowUtc"/> 的统计窗口。<see cref="ProviderQuotaWindow.ToUtc"/> 恒为当前时刻。</summary>
    public static ProviderQuotaWindow GetWindow(ProviderQuotaPlan plan, ProviderQuotaPeriodKind kind, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Mode == ProviderQuotaWindowMode.Rolling
            ? GetRollingWindow(kind, nowUtc)
            : GetFixedWindow(plan, kind, nowUtc);
    }

    /// <summary>
    /// 校准起点是否仍在当前窗口内生效：
    /// 起点早于窗口开始（周期已重置 / 已移出滚动窗口）或晚于当前时刻（尚未生效）都视为不生效。
    /// </summary>
    public static bool IsBaselineActive(ProviderQuotaPlan plan, ProviderQuotaWindow window, DateTimeOffset nowUtc)
        => plan.Baseline is { } baseline
            && baseline.StartedAtUtc >= window.FromUtc
            && baseline.StartedAtUtc <= nowUtc;

    private static ProviderQuotaWindow GetFixedWindow(ProviderQuotaPlan plan, ProviderQuotaPeriodKind kind, DateTimeOffset nowUtc)
    {
        if (kind == ProviderQuotaPeriodKind.Monthly)
        {
            return GetFixedMonthlyWindow(plan, nowUtc);
        }

        // 锚点缺失时用 Unix 纪元兜底：任何时刻都能得到一个确定的 5 小时 / 7 天窗口。
        var anchor = plan.CycleAnchorUtc ?? DateTimeOffset.UnixEpoch;
        var period = GetPeriod(kind);
        var steps = FloorDiv(nowUtc.UtcTicks - anchor.UtcTicks, period.Ticks);
        var start = anchor + TimeSpan.FromTicks(steps * period.Ticks);
        return new(start, nowUtc, start + period);
    }

    private static ProviderQuotaWindow GetFixedMonthlyWindow(ProviderQuotaPlan plan, DateTimeOffset nowUtc)
    {
        var localNow = ProviderQuotaTime.ToLocal(nowUtc);
        var (anchorDay, anchorTime) = plan.CycleAnchorUtc is { } anchorUtc
            ? (ProviderQuotaTime.ToLocal(anchorUtc).Day, ProviderQuotaTime.ToLocal(anchorUtc).TimeOfDay)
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

    private static ProviderQuotaWindow GetRollingWindow(ProviderQuotaPeriodKind kind, DateTimeOffset nowUtc)
        => kind switch
        {
            ProviderQuotaPeriodKind.FiveHours => new(nowUtc - TimeSpan.FromHours(5), nowUtc, null),
            ProviderQuotaPeriodKind.Weekly => new(nowUtc - TimeSpan.FromDays(7), nowUtc, null),
            // 滚动月按「向前一个自然月」计算而不是固定 30 天：3 月 31 日的窗口起点是 2 月 28/29 日。
            ProviderQuotaPeriodKind.Monthly => new(
                ProviderQuotaTime.ToUtc(ProviderQuotaTime.ToLocal(nowUtc).AddMonths(-1)), nowUtc, null),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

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

/// <summary>一个统计窗口。<see cref="NextResetUtc"/> 仅固定周期有值。</summary>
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
