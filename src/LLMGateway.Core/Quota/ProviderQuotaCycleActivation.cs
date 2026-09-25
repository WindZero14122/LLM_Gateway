namespace LLMGateway.Core.Quota;

/// <summary>「调用启动」恢复结果：<see cref="Plan"/> 为恢复后的方案，<see cref="Waiting"/> 表示周期尚未开始。</summary>
public sealed record ProviderQuotaRecoveryResult(ProviderQuotaPlan Plan, bool Changed, bool Waiting);

/// <summary>
/// 「调用启动」状态机：周期结束后不立即开始计时，等本供应商下一笔上游调用再启动新周期。
/// 纯函数 + 注入查询，不修改网关调用链——限额参考永远不影响下游调用。
/// </summary>
public static class ProviderQuotaCycleActivation
{
    /// <summary>周期结束时间（5h/周 = 起点 + 周期长；月 = 下一自然月锚点）。无起点时为 null。</summary>
    public static DateTimeOffset? GetPeriodEndUtc(ProviderQuotaPlan plan, ProviderQuotaPeriodKind kind, DateTimeOffset nowUtc)
    {
        if (plan.Baseline is not { } baseline)
        {
            return null;
        }

        return kind switch
        {
            ProviderQuotaPeriodKind.FiveHours => baseline.StartedAtUtc + TimeSpan.FromHours(5),
            ProviderQuotaPeriodKind.Weekly => baseline.StartedAtUtc + TimeSpan.FromDays(7),
            // 月限额不支持调用启动；走窗口计算器的自然月锚点兜底。
            _ => ProviderQuotaWindowCalculator.GetWindow(plan, kind, nowUtc).NextResetUtc
        };
    }

    /// <summary>
    /// 切换「调用启动」开关时的状态转换。
    /// 启用：武装当前时刻（之前的旧请求不能启动周期），不打断进行中的周期。
    /// 关闭：周期进行中保持原样；等待状态（无起点或周期已结束）以关闭时刻启动固定周期，
    /// 避免退回 Unix 纪元边界造成难以理解的重置时间。
    /// </summary>
    public static ProviderQuotaPlan SetCallActivation(
        ProviderQuotaPlan plan,
        ProviderQuotaPeriodKind kind,
        bool enabled,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!enabled)
        {
            var inProgress = plan.Baseline is { } baseline
                && nowUtc < (GetPeriodEndUtc(plan, kind, nowUtc) ?? nowUtc);
            var resolvedBaseline = inProgress
                ? plan.Baseline
                : new ProviderQuotaBaseline(nowUtc, 0m);
            return plan with { CallActivation = new ProviderQuotaCallActivation(false, null), Baseline = resolvedBaseline };
        }

        return plan with { CallActivation = new ProviderQuotaCallActivation(true, nowUtc) };
    }

    /// <summary>
    /// 恢复当前周期状态（每分钟限额刷新时调用；UI 长时间未打开也能按真实调用时间跨多轮追赶）。
    /// <paramref name="findFirstAttemptAtOrAfterUtc"/> 注入账本查询：返回该时刻及之后本供应商
    /// 第一笔上游尝试的 StartedAtUtc，没有则为 null。
    /// 周期进行中 → 原样返回；已结束 → 找到第一笔调用则启动新周期（初始额度 0），
    /// 找不到 → 进入等待状态（保留旧起点数据，等待态展示与判定由调用方处理）。
    /// </summary>
    public static async Task<ProviderQuotaRecoveryResult> RecoverAsync(
        ProviderQuotaPlan plan,
        ProviderQuotaPeriodKind kind,
        DateTimeOffset nowUtc,
        Func<DateTimeOffset, Task<DateTimeOffset?>> findFirstAttemptAtOrAfterUtc,
        int maxIterations = 64)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(findFirstAttemptAtOrAfterUtc);

        // 未启用调用启动：保持现有固定周期语义。
        if (plan.CallActivation is not { Enabled: true })
        {
            return new(plan, false, false);
        }

        var working = plan;
        var changed = false;
        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            if (working.Baseline is null)
            {
                // 没有周期起点时，由启用开关记录的武装时间界定可启动周期的第一笔调用。
                // 没有武装时间的旧配置无法安全区分历史调用，继续等待而不回溯账本。
                if (working.CallActivation is not { ArmedAtUtc: { } armedAt })
                {
                    return new(working, changed, true);
                }

                var firstArmedAttempt = await findFirstAttemptAtOrAfterUtc(armedAt).ConfigureAwait(false);
                if (firstArmedAttempt is null || firstArmedAttempt.Value < armedAt || firstArmedAttempt.Value > nowUtc)
                {
                    return new(working, changed, true);
                }

                // 首笔合格调用创建第一个周期；继续循环，以便长时间未刷新时追赶后续周期。
                working = working with { Baseline = new ProviderQuotaBaseline(firstArmedAttempt.Value, 0m) };
                changed = true;
                continue;
            }

            var periodEnd = GetPeriodEndUtc(working, kind, nowUtc);
            if (periodEnd is null || nowUtc < periodEnd.Value)
            {
                // 当前周期进行中。
                return new(working, changed, false);
            }

            // 周期已结束：从「周期结束」与「武装时间」的较晚者起寻找第一笔调用。
            var eligibleFrom = periodEnd.Value;
            if (working.CallActivation is { ArmedAtUtc: { } armed } && armed > eligibleFrom)
            {
                eligibleFrom = armed;
            }

            var firstAttempt = await findFirstAttemptAtOrAfterUtc(eligibleFrom).ConfigureAwait(false);
            if (firstAttempt is null || firstAttempt.Value > nowUtc)
            {
                // 没有新调用：保持等待（旧起点数据原样保留，仅作等待判定依据）。
                return new(working, changed, true);
            }

            // 第一笔真实调用启动新周期，初始额度 0；该笔调用计入新周期。
            working = working with { Baseline = new ProviderQuotaBaseline(firstAttempt.Value, 0m) };
            changed = true;
        }

        // 迭代上限（长时间未打开 UI 且周期极短）：保留最后恢复结果，下次刷新继续收敛。
        return new(working, changed, false);
    }
}
