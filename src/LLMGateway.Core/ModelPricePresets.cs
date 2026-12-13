namespace LLMGateway.Core;

/// <summary>
/// 内置主流国内模型的价格预设（每 1M tokens，CNY）。数据来源与生效日期见
/// docs/model-pricing-2026.md。按模型 ID（小写，含/不含供应商前缀均可）匹配；
/// 仅作为新建模型时的初始建议值，用户可随时修改，不会覆盖已配置的价格。
/// </summary>
public static class ModelPricePresets
{
    // key: 模型 ID（小写）；value: 四维价格（input / cached read / cache write / output）+ 币种。
    // 来源与生效日期见 docs/model-pricing-2026.md；标「估算」的为无官方 2026 数据的参考值。
    private static readonly Dictionary<string, (decimal? Input, decimal? CachedRead, decimal? CacheWrite, decimal? Output, string Currency)> Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        // ---- DeepSeek（官方 2026-08 抓取；deepseek-chat/reasoner 已停用并入 V4-Flash）----
        { "deepseek-v4-flash", (1m, 0.02m, null, 2m, "CNY") },
        { "deepseek-v4-pro", (3m, 0.025m, null, 6m, "CNY") },
        { "deepseek-chat", (2m, 0.5m, null, 8m, "CNY") },
        { "deepseek-reasoner", (4m, 1m, null, 16m, "CNY") },
        // ---- 阿里通义（官方 2026-05 定价）----
        { "qwen3.7-max", (12m, 1.2m, null, 36m, "CNY") },
        { "qwen3.7-plus", (3m, null, null, 12m, "CNY") },
        { "qwen3-max", (2.5m, null, null, 10m, "CNY") },
        { "qwen3.5-plus", (0.8m, null, null, 4.8m, "CNY") },
        { "qwen-max", (2.4m, null, null, 9.6m, "CNY") },
        { "qwen-turbo", (0.3m, null, null, 0.6m, "CNY") },
        // ---- 智谱 GLM（官方 2026-06 bigmodel.cn/pricing）----
        { "glm-5.2", (8m, 2m, null, 28m, "CNY") },
        { "glm-5.1", (6m, 1.3m, null, 24m, "CNY") },
        { "glm-5-turbo", (5m, 1.2m, null, 22m, "CNY") },
        { "glm-5", (4m, 1m, null, 18m, "CNY") },
        { "glm-4.7", (2m, 0.4m, null, 8m, "CNY") },
        { "glm-4.5-air", (0.8m, 0.16m, null, 2m, "CNY") },
        { "glm-4.7-flashx", (0.5m, 0.1m, null, 3m, "CNY") },
        { "glm-4.7-flash", (0m, 0m, null, 0m, "CNY") },
        // ---- 字节豆包（官方 2026-06 火山引擎）----
        { "doubao-seed-2.0-pro", (3.2m, 0.64m, null, 16m, "CNY") },
        { "doubao-2.1-pro", (6m, 1.2m, null, 30m, "CNY") },
        { "doubao-2.1-turbo", (3m, 0.6m, null, 15m, "CNY") },
        // ---- 月之暗面 Kimi（官方；k2.6 按美元计价）----
        { "kimi-k2.6", (0.95m, 0.16m, null, 4m, "USD") },
        { "kimi-k3", (20m, 2m, null, 100m, "CNY") },
        { "moonshot-v1-8k", (12m, 4m, null, 12m, "CNY") },
        { "moonshot-v1-32k", (24m, 8m, null, 24m, "CNY") },
        { "moonshot-v1-128k", (60m, 20m, null, 60m, "CNY") },
        // ---- 百度文心（估算，未获取到 2026 官方价）----
        { "ernie-4.5", (10m, 2.5m, null, 20m, "CNY") },
        { "ernie-3.5", (5m, 1.25m, null, 10m, "CNY") },
        { "ernie-turbo", (3m, 0.75m, null, 6m, "CNY") },
        // ---- 腾讯混元（估算，未获取到 2026 官方价）----
        { "hunyuan-turbo", (15m, 3.75m, null, 50m, "CNY") },
        { "hunyuan-pro", (30m, 7.5m, null, 100m, "CNY") },
        { "hunyuan-large", (30m, 7.5m, null, 100m, "CNY") },
        // ---- MiniMax（估算，未获取到 2026 官方价）----
        { "abab6.5s-chat", (1m, 0.25m, null, 2m, "CNY") },
        { "minimax-m1", (2m, 0.5m, null, 8m, "CNY") },
    };

    /// <summary>
    /// 按模型 ID 匹配预设：优先精确匹配；否则尝试"供应商名/模型名"格式的后半段；
    /// 最后尝试最长前缀匹配（如 "deepseek-chat" 匹配 "deepseek-chat-202607"）。
    /// </summary>
    public static ProviderModelPricing? TryGet(string? modelId, ProviderKind? providerKind = null)
    {
        if (CodexOAuthModelPresets.TryGet(providerKind, modelId) is { } codex)
        {
            return codex.Pricing;
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var normalized = modelId.Trim();
        // "供应商名/模型名"：取斜杠后一段再匹配。
        var slashIndex = normalized.IndexOf('/');
        if (slashIndex >= 0 && slashIndex < normalized.Length - 1)
        {
            normalized = normalized[(slashIndex + 1)..];
        }

        if (Presets.TryGetValue(normalized, out var exact))
        {
            return ToPricing(exact);
        }

        // 前缀匹配：找到最长命中前缀。
        (decimal? Input, decimal? CachedRead, decimal? CacheWrite, decimal? Output, string Currency)? best = null;
        var bestLength = 0;
        foreach (var (key, value) in Presets)
        {
            if (normalized.StartsWith(key, StringComparison.OrdinalIgnoreCase) && key.Length > bestLength)
            {
                best = value;
                bestLength = key.Length;
            }
        }

        return best is null ? null : ToPricing(best.Value);
    }

    private static ProviderModelPricing ToPricing((decimal? Input, decimal? CachedRead, decimal? CacheWrite, decimal? Output, string Currency) value)
        => new(value.Input, value.CachedRead, value.CacheWrite, value.Output, value.Currency);
}
