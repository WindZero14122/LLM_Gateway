using System.Globalization;
using LLMGateway.Core;
using LLMGateway.Core.Usage;

namespace LLMGateway.App;

internal sealed record SidebarCostMetric(string Value, string Label, string? Tooltip = null);
internal sealed record SidebarPricingPresentation(string State, string Countdown, bool? IsPeak);

/// <summary>Formatting shared by the production page and an isolated visual fixture.</summary>
internal static class SidebarCostPresentation
{
    internal const string PartialCostExplanation =
        "人民币估算成本，按请求时保存的价格和已上报用量计算，包含竞争池落选的上游调用。" +
        "缺少用量或价格的部分可能未计入，因此有记录时显示的金额可能只是已知部分；— 表示无法计算。";

    internal static IReadOnlyList<SidebarCostMetric> Format(SidebarCostSnapshot snapshot)
    {
        var summary = snapshot.Summary;
        var empty = summary.RequestCount == 0;
        var total = empty ? 0L : summary.InputTokens is { } input && summary.OutputTokens is { } output
            ? (long?)checked(input + output) : null;
        var speed = snapshot.Performance?.AverageOutputTokensPerSecond;
        return
        [
            new(Tokens(total), "总量", "输入 + 输出；输入已包含缓存，不重复相加。"),
            new(empty ? "¥0.00" : DisplayFormatters.FormatCost(summary.EstimatedCost, 2, "—"), "成本", PartialCostExplanation),
            new(Tokens(empty ? 0 : summary.CachedReadTokens), "缓存", "上游上报的缓存读取 Token。"),
            new(empty || summary.CacheHitRate is not { } hit ? "—" : hit.ToString("P1", CultureInfo.CurrentCulture), "命中率",
                CacheRateExplanation(summary)),
            new(Tokens(empty ? 0 : summary.InputTokens), "输入", "包含缓存的输入 Token。"),
            new(Tokens(empty ? 0 : summary.OutputTokens), "输出"),
            new(!empty && speed is >= 0 && double.IsFinite(speed.Value)
                ? speed.Value.ToString("N1", CultureInfo.CurrentCulture) + " Token/s" : "—", "速度", "成功调用的输出 Token 总量 / 有效生成时间总量。"),
            new(empty ? "—" : ((double)summary.SuccessfulRequestCount / summary.RequestCount).ToString("P1", CultureInfo.CurrentCulture),
                "成功率", "成功逻辑请求 / 逻辑请求总数。")
        ];
    }

    internal static string CacheRateExplanation(UsageSummary summary)
        => "仅计算输入与缓存读取均已知的调用：缓存读取 Token / 输入 Token。" +
            (summary.CacheMeasurementCoverage is { } coverage ? $" 已知样本覆盖输入量的 {coverage.ToString("P1", CultureInfo.CurrentCulture)}。" : "");

    internal static SidebarPricingPresentation FormatPricing(DeepSeekPricingPeriod period, DateTimeOffset now)
    {
        var state = period.IsPeak switch
        {
            true => "当前梁文峰时段",
            false => "当前梁文谷时段",
            _ => "时段未知"
        };
        var countdown = "切换时间未知";
        if (period.IsPeak is { } peak && period.NextTransition is { } transition)
        {
            var action = peak ? "休息" : "蹬";
            countdown = $"还可以{action}{FormatCountdown(transition - now)}";
        }
        return new(state, countdown, period.IsPeak);
    }

    internal static string FormatCountdown(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return "即将切换";

        var totalSeconds = (long)Math.Ceiling(remaining.Ticks / (double)TimeSpan.TicksPerSecond);
        var days = totalSeconds / 86_400;
        var hours = totalSeconds / 3_600 % 24;
        var minutes = totalSeconds / 60 % 60;
        var seconds = totalSeconds % 60;

        if (days > 0)
            return $"{days}天{(hours > 0 ? $"{hours}时" : string.Empty)}{(minutes > 0 ? $"{minutes}分" : string.Empty)}";
        if (totalSeconds >= 3_600)
            return $"{totalSeconds / 3_600}时{(minutes > 0 ? $"{minutes}分" : string.Empty)}";
        if (totalSeconds >= 60) return $"{totalSeconds / 60}分";
        return $"{seconds}秒";
    }

    private static string Tokens(long? value) => DisplayFormatters.FormatTokens(value, 1, unit: "", unknown: "—");
}
