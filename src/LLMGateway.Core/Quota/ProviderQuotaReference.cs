namespace LLMGateway.Core.Quota;

/// <summary>三种参考限额的周期种类。</summary>
public enum ProviderQuotaPeriodKind
{
    FiveHours = 0,
    Weekly = 1,
    Monthly = 2
}

/// <summary>圆环颜色状态：按当前显示口径表达，绿色/黄色/红色/未知灰。</summary>
public enum QuotaRingState
{
    Green = 0,
    Yellow = 1,
    Red = 2,
    Unknown = 3
}

/// <summary>
/// 额度校准状态。
/// <see cref="StartedAtUtc"/> 是额度刷新/周期重置时间；刷新时额度视为 100% 可用。
/// <see cref="InitialUsedCny"/> 保留旧名称以兼容已有 JSON，但当前语义是校准发生时供应商当前已使用的额度，
/// 不是周期开始时的初始额度。
/// <see cref="CalibratedAtUtc"/> 记录该当前用量对应的实际校准时刻；校准后只累计它之后的新调用。
/// 旧配置没有该字段时回退为 <see cref="StartedAtUtc"/>，保持旧版行为。
/// </summary>
public sealed record ProviderQuotaBaseline(
    DateTimeOffset StartedAtUtc,
    decimal InitialUsedCny,
    DateTimeOffset? CalibratedAtUtc = null)
{
    public DateTimeOffset EffectiveCalibratedAtUtc => CalibratedAtUtc ?? StartedAtUtc;
}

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
public sealed record ProviderQuotaReference(
    int Version,
    bool Enabled,
    ProviderQuotaPlanSet Plans,
    bool BalanceEnabled = false,
    string? CustomBalanceEndpointUrl = null)
{
    public const int CurrentVersion = 1;

    public static ProviderQuotaReference Default { get; }
        = new(CurrentVersion, false, ProviderQuotaPlanSet.Default);
}
