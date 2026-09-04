namespace LLMGateway.Core.Quota;

/// <summary>三种参考限额的周期种类。</summary>
public enum ProviderQuotaPeriodKind
{
    FiveHours = 0,
    Weekly = 1,
    Monthly = 2
}

/// <summary>
/// 周期模式：Fixed = 以基准时间为锚点的固定周期（到期重置）；
/// Rolling = 始终统计当前时刻向前一个周期长度的滚动窗口。
/// </summary>
public enum ProviderQuotaWindowMode
{
    Fixed = 0,
    Rolling = 1
}

/// <summary>圆环颜色状态：&lt;50% 绿、50-80% 黄、≥80% 红、无法估算灰。</summary>
public enum QuotaRingState
{
    Green = 0,
    Yellow = 1,
    Red = 2,
    Unknown = 3
}

/// <summary>
/// 校准产生的统计起点：从 <see cref="StartedAtUtc"/> 起以 <see cref="InitialUsedCny"/>
/// 作为初始已用额度继续统计。校准是「重新设定起点」，不是对既有统计结果加减偏移量；
/// 再次校准会整体替换旧起点。
/// </summary>
public sealed record ProviderQuotaBaseline(DateTimeOffset StartedAtUtc, decimal InitialUsedCny);

/// <summary>单个限额方案配置。全部字段只属于「限额参考」展示功能，网关运行时永不读取。</summary>
public sealed record ProviderQuotaPlan(
    bool Enabled,
    ProviderQuotaWindowMode Mode,
    decimal? LimitCny,
    DateTimeOffset? CycleAnchorUtc,
    ProviderQuotaBaseline? Baseline)
{
    public static ProviderQuotaPlan Disabled { get; }
        = new(false, ProviderQuotaWindowMode.Fixed, null, null, null);
}

/// <summary>三种限额方案的集合。</summary>
public sealed record ProviderQuotaPlanSet(
    ProviderQuotaPlan FiveHour,
    ProviderQuotaPlan Weekly,
    ProviderQuotaPlan Monthly)
{
    public static ProviderQuotaPlanSet Default { get; }
        = new(ProviderQuotaPlan.Disabled, ProviderQuotaPlan.Disabled, ProviderQuotaPlan.Disabled);

    public ProviderQuotaPlan GetPlan(ProviderQuotaPeriodKind kind) => kind switch
    {
        ProviderQuotaPeriodKind.FiveHours => FiveHour,
        ProviderQuotaPeriodKind.Weekly => Weekly,
        _ => Monthly
    };

    public ProviderQuotaPlanSet WithPlan(ProviderQuotaPeriodKind kind, ProviderQuotaPlan plan) => kind switch
    {
        ProviderQuotaPeriodKind.FiveHours => this with { FiveHour = plan },
        ProviderQuotaPeriodKind.Weekly => this with { Weekly = plan },
        _ => this with { Monthly = plan }
    };
}

/// <summary>
/// 供应商「限额参考」配置，持久化于 providers.QuotaReferenceJson。
/// 硬边界：该配置仅供桌面 UI 展示与提醒，不参与路由、鉴权、启停或任何下游调用判断。
/// </summary>
public sealed record ProviderQuotaReference(int Version, bool Enabled, ProviderQuotaPlanSet Plans)
{
    public const int CurrentVersion = 1;

    public static ProviderQuotaReference Default { get; }
        = new(CurrentVersion, false, ProviderQuotaPlanSet.Default);
}
