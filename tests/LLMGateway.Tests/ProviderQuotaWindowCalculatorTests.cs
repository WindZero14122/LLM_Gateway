using LLMGateway.Core.Quota;

namespace LLMGateway.Tests;

public sealed class ProviderQuotaWindowCalculatorTests
{
    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute)
        => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static DateTimeOffset UtcLocal(int year, int month, int day, int hour, int minute)
        => ProviderQuotaTime.ToUtc(new DateTime(year, month, day, hour, minute, 0));

    [Fact]
    public void Fixed_five_hour_window_starts_at_anchor_within_first_period()
    {
        var anchor = Utc(2026, 9, 4, 5, 0);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, anchor, null);
        var now = anchor.AddHours(3.5);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, now);

        Assert.Equal(anchor, window.FromUtc);
        Assert.Equal(now, window.ToUtc);
        Assert.Equal(anchor.AddHours(5), window.NextResetUtc);
    }

    [Fact]
    public void Fixed_five_hour_window_steps_forward_after_multiple_periods()
    {
        var anchor = Utc(2026, 9, 4, 5, 0);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, anchor, null);
        var now = anchor.AddHours(13.5);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, now);

        Assert.Equal(anchor.AddHours(10), window.FromUtc);
        Assert.Equal(anchor.AddHours(15), window.NextResetUtc);
    }

    [Fact]
    public void Fixed_anchor_in_future_uses_previous_window()
    {
        var now = Utc(2026, 9, 4, 8, 30);
        var anchor = now.AddHours(2);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, anchor, null);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, now);

        Assert.Equal(anchor.AddHours(-5), window.FromUtc);
        Assert.True(window.FromUtc < now);
        Assert.Equal(anchor, window.NextResetUtc);
    }

    [Fact]
    public void Fixed_missing_anchor_falls_back_to_deterministic_epoch_steps()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, null, null);
        var now = Utc(2026, 9, 4, 8, 30);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.Weekly, now);

        Assert.True(window.FromUtc <= now);
        Assert.Equal(window.FromUtc.AddDays(7), window.NextResetUtc);
        // 纪元兜底：起点必须是完整周期的整数倍。
        Assert.Equal(0, (now - window.FromUtc).Ticks % TimeSpan.FromDays(7).Ticks);
    }

    [Fact]
    public void Fixed_weekly_window_steps_by_seven_days()
    {
        var anchor = Utc(2026, 8, 31, 0, 0);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, anchor, null);
        var now = Utc(2026, 9, 8, 12, 0);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.Weekly, now);

        Assert.Equal(anchor.AddDays(7), window.FromUtc);
        Assert.Equal(anchor.AddDays(14), window.NextResetUtc);
    }

    [Fact]
    public void Fixed_monthly_anchor_day_clamps_to_month_end()
    {
        // 锚点：1 月 31 日 08:00（本地）。2 月没有 31 日 → 收敛到 2 月 28 日（2026 非闰年）。
        var anchor = UtcLocal(2026, 1, 31, 8, 0);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, anchor, null);
        var now = UtcLocal(2026, 2, 10, 10, 0);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.Monthly, now);

        Assert.Equal(new DateTime(2026, 1, 31, 8, 0, 0), ProviderQuotaTime.ToLocal(window.FromUtc));
        Assert.Equal(new DateTime(2026, 2, 28, 8, 0, 0), ProviderQuotaTime.ToLocal(window.NextResetUtc!.Value));
    }

    [Fact]
    public void Fixed_monthly_anchor_clamps_to_leap_day()
    {
        // 2024 闰年：锚点 1 月 31 日 08:00，下一窗口 2 月 29 日 08:00。
        var anchor = UtcLocal(2024, 1, 31, 8, 0);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, anchor, null);
        var now = UtcLocal(2024, 2, 10, 10, 0);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.Monthly, now);

        Assert.Equal(new DateTime(2024, 2, 29, 8, 0, 0), ProviderQuotaTime.ToLocal(window.NextResetUtc!.Value));
    }

    [Fact]
    public void Fixed_monthly_start_falls_in_current_month()
    {
        var anchor = UtcLocal(2026, 9, 4, 13, 0);
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, anchor, null);
        var now = UtcLocal(2026, 9, 4, 15, 0);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.Monthly, now);

        Assert.Equal(new DateTime(2026, 9, 4, 13, 0, 0), ProviderQuotaTime.ToLocal(window.FromUtc));
        Assert.Equal(new DateTime(2026, 10, 4, 13, 0, 0), ProviderQuotaTime.ToLocal(window.NextResetUtc!.Value));
    }

    [Fact]
    public void Rolling_five_hour_window_is_last_five_hours()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Rolling, 100m, null, null);
        var now = Utc(2026, 9, 4, 8, 30);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, now);

        Assert.Equal(now.AddHours(-5), window.FromUtc);
        Assert.Null(window.NextResetUtc);
    }

    [Fact]
    public void Rolling_monthly_window_is_previous_calendar_month_boundary()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Rolling, 100m, null, null);
        var now = UtcLocal(2026, 3, 31, 10, 0);

        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.Monthly, now);

        // 3 月 31 日向前一个自然月 = 2 月 28 日（AddMonths 收敛），而不是固定 30 天。
        Assert.Equal(new DateTime(2026, 2, 28, 10, 0, 0), ProviderQuotaTime.ToLocal(window.FromUtc));
        Assert.Null(window.NextResetUtc);
    }

    [Fact]
    public void Baseline_activity_requires_start_inside_window_and_reached()
    {
        var plan = new ProviderQuotaPlan(true, ProviderQuotaWindowMode.Fixed, 100m, Utc(2026, 9, 4, 5, 0), null);
        var now = Utc(2026, 9, 4, 8, 30);
        var window = ProviderQuotaWindowCalculator.GetWindow(plan, ProviderQuotaPeriodKind.FiveHours, now);

        var inside = plan with { Baseline = new ProviderQuotaBaseline(Utc(2026, 9, 4, 6, 0), 35m) };
        var expired = plan with { Baseline = new ProviderQuotaBaseline(Utc(2026, 9, 4, 4, 0), 35m) };
        var future = plan with { Baseline = new ProviderQuotaBaseline(Utc(2026, 9, 4, 9, 0), 35m) };

        Assert.True(ProviderQuotaWindowCalculator.IsBaselineActive(inside, window, now));
        Assert.False(ProviderQuotaWindowCalculator.IsBaselineActive(expired, window, now));
        Assert.False(ProviderQuotaWindowCalculator.IsBaselineActive(future, window, now));
        Assert.False(ProviderQuotaWindowCalculator.IsBaselineActive(plan, window, now));
    }
}
