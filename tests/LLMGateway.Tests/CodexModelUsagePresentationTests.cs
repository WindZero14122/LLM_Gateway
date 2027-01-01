using LLMGateway.App;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class CodexModelUsagePresentationTests
{
    [Fact]
    public void Formats_tokens_with_k_m_yi_units_and_cny_with_two_decimals()
    {
        var now = DateTimeOffset.UtcNow;
        var slice = new CodexModelUsageSlice(
            now.AddDays(-7),
            now,
            IsTruncated: false,
            Models:
            [
                new CodexModelUsageObservation(
                    "gpt-6.2-sol", 3_799, 3_799,
                    InputTokens: 751_971_854, InputMeasuredAttempts: 3_636,
                    CachedInputTokens: 734_302_652, CacheMeasuredAttempts: 3_636,
                    OutputTokens: 1_103_732, OutputMeasuredAttempts: 3_636,
                    UncachedInputTokens: 17_669_202, UncachedInputMeasuredAttempts: 3_636,
                    TotalTokens: 753_075_586,
                    EstimatedApiCostCny: 619.2073m,
                    PricedAttemptCount: 3_799,
                    LongContextAttemptCount: 736,
                    FastTierAttemptCount: 12),
                new CodexModelUsageObservation(
                    "gpt-6-luna", 1_903, 1_903,
                    InputTokens: 255_889_393, InputMeasuredAttempts: 1_831,
                    CachedInputTokens: 246_204_803, CacheMeasuredAttempts: 1_831,
                    OutputTokens: 980_183, OutputMeasuredAttempts: 1_831,
                    UncachedInputTokens: 9_684_590, UncachedInputMeasuredAttempts: 1_831,
                    TotalTokens: 256_869_576,
                    EstimatedApiCostCny: 24.7584m,
                    PricedAttemptCount: 1_823)
            ]);

        var view = CodexModelUsagePresentation.Build(slice);

        Assert.Null(view.StatusText);
        Assert.Equal("10.1亿", view.TotalTokensText);
        Assert.Equal("≈ ¥643.97", view.TotalCostText);
        Assert.Equal(2, view.Rows.Count);

        var sol = view.Rows[0];
        Assert.Equal("gpt-6.2-sol", sol.ModelId);
        Assert.Equal("7.53亿", sol.TotalTokensText);
        Assert.Equal("≈ ¥619.21", sol.CostText);
        Assert.Equal("输入 7.5亿 · 缓存 7.3亿 (98%) · 输出 1.1M", sol.BreakdownText);
        Assert.Contains("753,075,586", sol.ToolTipText);
        Assert.Contains("17,669,202", sol.ToolTipText);
        Assert.Contains("3,799 次请求", sol.ToolTipText);
        Assert.Contains("736 次长上下文", sol.ToolTipText);
        Assert.Contains("12 次 Fast/Priority 档位", sol.ToolTipText);

        var luna = view.Rows[1];
        Assert.Equal("2.57亿", luna.TotalTokensText);
        Assert.Equal("≈ ¥24.76", luna.CostText);
        Assert.Contains("输出 980.2K", luna.BreakdownText);
        Assert.DoesNotContain("长上下文", luna.ToolTipText);
    }

    [Fact]
    public void Handles_empty_and_truncated_slices_and_unknown_cost()
    {
        var now = DateTimeOffset.UtcNow;
        var empty = CodexModelUsagePresentation.Build(new CodexModelUsageSlice(now.AddDays(-7), now, false, []));
        Assert.Equal("—", empty.TotalTokensText);
        Assert.Equal("—", empty.TotalCostText);
        Assert.Equal("近 7 天暂无此账号的网关记录。", empty.StatusText);

        var truncated = CodexModelUsagePresentation.Build(new CodexModelUsageSlice(
            now.AddDays(-7),
            now,
            IsTruncated: true,
            Models:
            [
                new CodexModelUsageObservation(
                    "custom-model", 1, 1, 1000, 1, null, 0, 500, 1, null, 0,
                    TotalTokens: 1500, EstimatedApiCostCny: null)
            ]));
        Assert.Equal("仅显示前 64 个模型（按等效金额与总 Token 排序）。", truncated.StatusText);
        Assert.Equal("1.5K", truncated.TotalTokensText);
        Assert.Equal("—", truncated.TotalCostText);
        Assert.Equal("输入 1K · 输出 500", truncated.Rows[0].BreakdownText);
    }
}
