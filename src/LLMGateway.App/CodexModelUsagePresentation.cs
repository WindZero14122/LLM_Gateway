using System.Globalization;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

internal sealed record CodexModelUsageRowView(
    string ModelId,
    string TotalTokensText,
    string CostText,
    string BreakdownText,
    string ToolTipText);

internal sealed record CodexModelUsageSummaryView(
    string TotalTokensText,
    string TotalCostText,
    string? StatusText,
    IReadOnlyList<CodexModelUsageRowView> Rows);

internal static class CodexModelUsagePresentation
{
    internal static CodexModelUsageSummaryView Build(CodexModelUsageSlice slice)
    {
        ArgumentNullException.ThrowIfNull(slice);
        var rows = slice.Models.Take(64).ToArray();
        if (rows.Length == 0)
        {
            return new CodexModelUsageSummaryView("—", "—", "近 7 天暂无此账号的网关记录。", []);
        }

        long? totalTokens = null;
        decimal? totalCostCny = null;
        var rowViews = new List<CodexModelUsageRowView>(rows.Length);
        foreach (var row in rows)
        {
            if (row.TotalTokens is { } rowTokens)
            {
                totalTokens = (totalTokens ?? 0L) + rowTokens;
            }

            if (row.EstimatedApiCostCny is { } rowCost)
            {
                totalCostCny = (totalCostCny ?? 0m) + rowCost;
            }

            rowViews.Add(BuildRow(row));
        }

        var status = slice.IsTruncated ? "仅显示前 64 个模型（按等效金额与总 Token 排序）。" : null;
        return new CodexModelUsageSummaryView(
            FormatTotalTokens(totalTokens),
            FormatEquivalentCny(totalCostCny),
            status,
            rowViews);
    }

    internal static CodexModelUsageRowView BuildRow(CodexModelUsageObservation row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new CodexModelUsageRowView(
            row.UpstreamModelId,
            FormatTotalTokens(row.TotalTokens),
            FormatEquivalentCny(row.EstimatedApiCostCny),
            BuildBreakdown(row),
            BuildToolTip(row));
    }

    internal static string FormatTotalTokens(long? tokens)
        => DisplayFormatters.FormatTokens(tokens, decimals: 2, unit: "", unknown: "—");

    internal static string FormatBreakdownTokens(long? tokens)
        => DisplayFormatters.FormatTokens(tokens, decimals: 1, unit: "", unknown: "—");

    internal static string FormatEquivalentCny(decimal? costCny)
        => costCny is { } value
            ? "≈ " + DisplayFormatters.FormatCost(value, decimals: 2)
            : "—";

    private static string BuildBreakdown(CodexModelUsageObservation row)
    {
        var parts = new List<string>(3);
        if (row.InputTokens is { } input)
        {
            parts.Add("输入 " + FormatBreakdownTokens(input));
        }

        if (row.CachedInputTokens is { } cached)
        {
            var hitSuffix = row.InputTokens is > 0 and { } totalInput
                ? $" ({Math.Round(cached * 100d / totalInput, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}%)"
                : string.Empty;
            parts.Add("缓存 " + FormatBreakdownTokens(cached) + hitSuffix);
        }

        if (row.OutputTokens is { } output)
        {
            parts.Add("输出 " + FormatBreakdownTokens(output));
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : "暂无 Token 明细";
    }

    private static string BuildToolTip(CodexModelUsageObservation row)
    {
        var lines = new List<string>
        {
            row.UpstreamModelId,
            $"总 Token：{Raw(row.TotalTokens)}",
            $"未缓存输入：{Raw(row.UncachedInputTokens)} · 缓存输入：{Raw(row.CachedInputTokens)} · 输出：{Raw(row.OutputTokens)}",
            $"{row.RequestCount:N0} 次请求 · {row.AttemptCount:N0} 次尝试"
        };

        if (row.EstimatedApiCostCny is { } costCny)
        {
            lines.Add($"等效 API 金额：{DisplayFormatters.FormatCost(costCny, decimals: 2)}（按 1 USD = {CurrencyExchangeRates.UsdToCny.ToString("0.##", CultureInfo.InvariantCulture)} CNY，覆盖 {row.PricedAttemptCount:N0}/{row.AttemptCount:N0} 次尝试，非套餐扣费）");
        }
        else
        {
            lines.Add("等效 API 金额：暂无可用价格");
        }

        if (row.LongContextAttemptCount > 0)
        {
            lines.Add($"含 {row.LongContextAttemptCount:N0} 次长上下文（>272K）");
        }

        if (row.FastTierAttemptCount > 0)
        {
            lines.Add($"含 {row.FastTierAttemptCount:N0} 次 Fast/Priority 档位");
        }

        return string.Join(Environment.NewLine, lines);

        static string Raw(long? value) => value is { } number
            ? number.ToString("N0", CultureInfo.InvariantCulture)
            : "未知";
    }
}
