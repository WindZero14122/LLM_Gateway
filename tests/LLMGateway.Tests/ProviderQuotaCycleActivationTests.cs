using LLMGateway.Core.Quota;

namespace LLMGateway.Tests;

public sealed class ProviderQuotaCycleActivationTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 9, 4, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Anchor.AddHours(3.5); // 第一周期进行中

    [Fact]
    public void Enable_arms_at_now_and_preserves_in_progress_baseline()
    {
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Anchor, 20m));

        var updated = ProviderQuotaCycleActivation.SetCallActivation(plan, ProviderQuotaPeriodKind.FiveHours, true, Now);

        Assert.NotNull(updated.CallActivation);
        Assert.True(updated.CallActivation!.Enabled);
        Assert.Equal(Now, updated.CallActivation.ArmedAtUtc);
        // 启用不打断进行中的周期。
        Assert.Equal(plan.Baseline, updated.Baseline);
    }

    [Fact]
    public void Disable_while_in_progress_keeps_baseline()
    {
        var baseline = new ProviderQuotaBaseline(Anchor, 20m);
        var plan = new ProviderQuotaPlan(true, 100m, baseline, new ProviderQuotaCallActivation(true, Anchor));

        var updated = ProviderQuotaCycleActivation.SetCallActivation(plan, ProviderQuotaPeriodKind.FiveHours, false, Now);

        Assert.False(updated.CallActivation!.Enabled);
        Assert.Equal(baseline, updated.Baseline);
    }

    [Fact]
    public void Disable_while_waiting_starts_fixed_period_at_disable_time()
    {
        // 周期已结束（起点 5.5h 前，5h 周期）→ 等待状态：以关闭时刻重启固定周期。
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-5.5), 35m),
            new ProviderQuotaCallActivation(true, Now.AddHours(-6)));

        var updated = ProviderQuotaCycleActivation.SetCallActivation(plan, ProviderQuotaPeriodKind.FiveHours, false, Now);

        Assert.False(updated.CallActivation!.Enabled);
        Assert.NotNull(updated.Baseline);
        Assert.Equal(Now, updated.Baseline!.StartedAtUtc);
        Assert.Equal(0m, updated.Baseline.InitialUsedCny);
    }

    [Fact]
    public void Disable_with_no_baseline_starts_fixed_period_at_disable_time()
    {
        var plan = new ProviderQuotaPlan(true, 100m, null, new ProviderQuotaCallActivation(true, Now.AddHours(-1)));

        var updated = ProviderQuotaCycleActivation.SetCallActivation(plan, ProviderQuotaPeriodKind.Weekly, false, Now);

        Assert.Equal(Now, updated.Baseline!.StartedAtUtc);
    }

    [Fact]
    public async Task Recover_disabled_plan_is_unchanged()
    {
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-6), 35m));

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now, _ => Task.FromResult<DateTimeOffset?>(null));

        Assert.False(result.Changed);
        Assert.False(result.Waiting);
        Assert.Equal(plan, result.Plan);
    }

    [Fact]
    public async Task Recover_in_progress_period_is_unchanged()
    {
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Anchor, 35m),
            new ProviderQuotaCallActivation(true, Anchor));

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now, _ => throw new InvalidOperationException("不应查询"));

        Assert.False(result.Changed);
        Assert.False(result.Waiting);
    }

    [Fact]
    public async Task Recover_ended_period_without_attempt_enters_waiting()
    {
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-6), 35m),
            new ProviderQuotaCallActivation(true, Now.AddHours(-10)));

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now, _ => Task.FromResult<DateTimeOffset?>(null));

        Assert.False(result.Changed);
        Assert.True(result.Waiting);
        // 旧起点保留作等待判定依据。
        Assert.Equal(plan.Baseline, result.Plan.Baseline);
    }

    [Fact]
    public async Task Recover_starts_new_cycle_at_first_attempt_after_period_end()
    {
        // 起点 6h 前 → 5h 周期已于 1h 前结束；周期结束后 30 分钟出现第一笔调用。
        var firstAttempt = Now.AddHours(-0.5);
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-6), 35m),
            new ProviderQuotaCallActivation(true, Now.AddHours(-10)));

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now,
            from => Task.FromResult<DateTimeOffset?>(from <= firstAttempt ? firstAttempt : null));

        Assert.True(result.Changed);
        Assert.False(result.Waiting);
        Assert.Equal(firstAttempt, result.Plan.Baseline!.StartedAtUtc);
        Assert.Equal(0m, result.Plan.Baseline.InitialUsedCny);
    }

    [Fact]
    public async Task Recover_catches_up_across_multiple_ended_cycles()
    {
        // 5h 周期，起点 30 小时前 → 跨 6 轮已结束周期；每个周期边界都恰有调用
        // （连续使用场景）→ 逐轮追赶，最终恢复为「起点 = 当前时刻」的进行中周期。
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-30), 0m),
            new ProviderQuotaCallActivation(true, Now.AddHours(-40)));
        var queries = new List<DateTimeOffset>();

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now,
            from =>
            {
                queries.Add(from);
                // 每个查询窗口的开头都有调用（连续使用场景）。
                return Task.FromResult<DateTimeOffset?>(from);
            });

        Assert.True(result.Changed);
        Assert.False(result.Waiting);
        Assert.Equal(Now, result.Plan.Baseline!.StartedAtUtc);
        Assert.Equal(0m, result.Plan.Baseline.InitialUsedCny);
        // 迭代步进：每次查询起点是上一周期的结束，严格递增。
        Assert.True(queries.Count >= 5 && queries.Count <= 64);
        for (var i = 1; i < queries.Count; i++)
        {
            Assert.True(queries[i] > queries[i - 1]);
        }
    }

    [Fact]
    public async Task Recover_ignores_attempts_before_armed_at()
    {
        // 启用发生在周期结束之后：武装时间晚于周期结束 → 之前的旧调用不能启动周期。
        // 账本查询只返回 from 之后的调用：旧调用早于武装时间 → 查询返回 null。
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(-6), 35m),
            new ProviderQuotaCallActivation(true, Now.AddMinutes(-10)));
        var oldAttempt = Now.AddMinutes(-30); // 武装之前

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now,
            from => Task.FromResult<DateTimeOffset?>(oldAttempt >= from ? oldAttempt : null));

        Assert.True(result.Waiting);
        Assert.False(result.Changed);
    }

    [Fact]
    public async Task Recover_with_no_baseline_waits_until_armed_first_attempt()
    {
        var armedAt = Now.AddMinutes(-20);
        var plan = new ProviderQuotaPlan(true, 100m, null, new ProviderQuotaCallActivation(true, armedAt));
        var firstAttempt = Now.AddMinutes(-5);
        DateTimeOffset? queriedFrom = null;

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now,
            from =>
            {
                queriedFrom = from;
                return Task.FromResult<DateTimeOffset?>(firstAttempt);
            });

        Assert.Equal(armedAt, queriedFrom);
        Assert.True(result.Changed);
        Assert.False(result.Waiting);
        Assert.Equal(firstAttempt, result.Plan.Baseline!.StartedAtUtc);
        Assert.Equal(0m, result.Plan.Baseline.InitialUsedCny);
    }

    [Fact]
    public async Task Recover_with_no_baseline_and_no_attempt_remains_waiting()
    {
        var plan = new ProviderQuotaPlan(true, 100m, null,
            new ProviderQuotaCallActivation(true, Now.AddMinutes(-20)));

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now,
            _ => Task.FromResult<DateTimeOffset?>(null));

        Assert.True(result.Waiting);
        Assert.False(result.Changed);
        Assert.Null(result.Plan.Baseline);
    }

    [Fact]
    public async Task Recover_with_no_baseline_ignores_attempt_before_armed_at()
    {
        var armedAt = Now.AddMinutes(-20);
        var plan = new ProviderQuotaPlan(true, 100m, null,
            new ProviderQuotaCallActivation(true, armedAt));
        var oldAttempt = armedAt.AddTicks(-1);

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now,
            _ => Task.FromResult<DateTimeOffset?>(oldAttempt));

        Assert.True(result.Waiting);
        Assert.False(result.Changed);
        Assert.Null(result.Plan.Baseline);
    }

    [Fact]
    public async Task Recover_with_no_baseline_and_missing_arm_does_not_search_history()
    {
        var plan = new ProviderQuotaPlan(true, 100m, null,
            new ProviderQuotaCallActivation(true, null));

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now,
            _ => throw new InvalidOperationException("An unarmed legacy plan must not search historical calls."));

        Assert.True(result.Waiting);
        Assert.False(result.Changed);
        Assert.Null(result.Plan.Baseline);
    }

    [Fact]
    public async Task Recover_future_baseline_counts_as_in_progress()
    {
        // 未来校准（尚未到达）：不算结束，保持原样。
        var plan = new ProviderQuotaPlan(true, 100m, new ProviderQuotaBaseline(Now.AddHours(1), 35m),
            new ProviderQuotaCallActivation(true, Now));

        var result = await ProviderQuotaCycleActivation.RecoverAsync(
            plan, ProviderQuotaPeriodKind.FiveHours, Now, _ => Task.FromResult<DateTimeOffset?>(null));

        Assert.False(result.Changed);
        Assert.False(result.Waiting);
    }
}
