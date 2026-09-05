namespace LLMGateway.Core.Quota;

/// <summary>三种参考限额的周期种类。</summary>
public enum ProviderQuotaPeriodKind
{
    FiveHours = 0,
    Weekly = 1,
    Monthly = 2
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
/// v0.9.12 起 <see cref="StartedAtUtc"/> 同时是固定周期的锚点：周期边界按它循环推算，
/// 周期重置后初始额度自动失效。
/// </summary>
public sealed record ProviderQuotaBaseline(DateTimeOffset StartedAtUtc, decimal InitialUsedCny);

/// <summary>
/// 「调用启动」配置（v0.9.14，仅 5 小时/周限额）：周期结束后不立即开始计时，
/// 等到本供应商下一笔上游调用再启动新周期。
/// <see cref="ArmedAtUtc"/> 表示从什么时刻之后开始寻找第一笔调用（启用开关的时间），
/// 防止启用之前的旧请求误启动周期。
/// </summary>
public sealed record ProviderQuotaCallActivation(bool Enabled, DateTimeOffset? ArmedAtUtc);

/// <summary>
/// 单个限额方案配置（固定周期）。
/// 未校准时窗口按默认锚点（Unix 纪元 / 自然月 1 日）推算；校准后按校准起点循环。
/// <see cref="CallActivation"/> 仅 5 小时/周限额使用，月限额恒为 null（不支持调用启动）。
/// 全部字段只属于「限额参考」展示功能，网关运行时永不读取。
/// </summary>
public sealed record ProviderQuotaPlan(
    bool Enabled,
    decimal? LimitCny,
    ProviderQuotaBaseline? Baseline,
    ProviderQuotaCallActivation? CallActivation = null)
{
    public static ProviderQuotaPlan Disabled { get; }
        = new(false, null, null);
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
