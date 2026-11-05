namespace LLMGateway.Core;

/// <summary>
/// Built-in, user-visible model family metadata. This is deliberately kept
/// separate from provider capability claims: a provider may expose only a
/// subset of a model family's native modalities.
/// </summary>
public sealed record ModelArchitectureInfo(
    string Family,
    string Architecture,
    string Parameters,
    string ContextWindow,
    string Modalities,
    string Notes);

public static class ModelCatalogPresets
{
    private static readonly Dictionary<string, ModelArchitectureInfo> Presets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deepseek-v4-flash"] = new("DeepSeek V4", "稀疏 MoE + DSA 稀疏注意力", "284B 总参数 / 13B 激活", "1M", "文本、图片（以供应商接口为准）", "支持思考与非思考模式；官方公布的 V4-Flash 参数与注意力特征。"),
        ["deepseek-v4-pro"] = new("DeepSeek V4", "稀疏 MoE + DSA 稀疏注意力", "1.6T 总参数 / 49B 激活", "1M", "文本、图片（以供应商接口为准）", "支持思考与非思考模式。"),
        ["qwen3-235b-a22b"] = new("Qwen3", "MoE Transformer", "235B 总参数 / 22B 激活", "128K", "文本", "Qwen 官方公布的 Qwen3 MoE 型号。"),
        ["qwen3-30b-a3b"] = new("Qwen3", "MoE Transformer", "30B 总参数 / 3B 激活", "128K", "文本", "Qwen 官方公布的 Qwen3 MoE 型号。"),
        ["qwen3-32b"] = new("Qwen3", "Dense Transformer", "32B", "128K", "文本", "Qwen 官方公布的 Qwen3 Dense 型号。"),
        ["glm-5"] = new("GLM-5", "供应商未完整公开", "未公开", "以供应商为准", "文本、图片（以供应商接口为准）", "架构细节以智谱官方模型卡为准。"),
        ["glm-4.7"] = new("GLM-4.7", "供应商未完整公开", "未公开", "以供应商为准", "文本、图片（以供应商接口为准）", "架构细节以智谱官方模型卡为准。"),
        ["kimi-k2.6"] = new("Kimi K2", "供应商未完整公开", "未公开", "以供应商为准", "文本、图片（以供应商接口为准）", "架构细节以月之暗面官方模型卡为准。"),
        ["gemini-2.5-pro"] = new("Gemini 2.5", "供应商未完整公开", "未公开", "1,048,576 tokens", "文本、图片、音频、视频、PDF", "Google API 文档列出的输入模态与上下文限制。"),
        ["gemini-4-argon"] = new("Gemini 4 Argon", "DeepMind 深度推理多模态架构", "未公开", "1,048,576 tokens", "文本、图片、音频、视频、PDF", "Google DeepMind 官方正式发布的 Gemini 4 系列前沿模型，支持长流程与复杂工程推理。"),
        ["gemini-4-carbon"] = new("Gemini 4 Carbon", "DeepMind 深度推理多模态架构", "未公开", "1,048,576 tokens", "文本、图片、音频、视频、PDF", "Google Gemini 4 系列后续前沿模型，面向复杂工程与自主任务。"),
        ["claude-sonnet-4"] = new("Claude 4", "供应商未完整公开", "未公开", "以供应商为准", "文本、图片", "Anthropic 未在 API 文档中公开完整参数架构。"),
        ["gpt-4.1"] = new("GPT-4.1", "供应商未完整公开", "未公开", "以供应商为准", "文本、图片", "OpenAI 未在 API 文档中公开完整参数架构。"),
        ["llama-4-scout"] = new("Llama 4", "MoE Transformer", "以 Meta 模型卡为准", "以供应商为准", "文本、图片", "不同托管商可能暴露不同上下文与模态能力。"),
        ["mistral-large"] = new("Mistral Large", "供应商未完整公开", "未公开", "以供应商为准", "文本、图片（以供应商接口为准）", "不同版本和托管商的能力可能不同。")
    };

    public static ModelArchitectureInfo? TryGet(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var normalized = modelId.Trim();
        var slash = normalized.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < normalized.Length)
        {
            normalized = normalized[(slash + 1)..];
        }

        if (Presets.TryGetValue(normalized, out var exact))
        {
            return exact;
        }

        return Presets
            .Where(pair => normalized.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(pair => pair.Key.Length)
            .Select(pair => pair.Value)
            .FirstOrDefault();
    }
}
