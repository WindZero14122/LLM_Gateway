using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class ModelNameFormatterTests
{
    [Theory]
    [InlineData("deepseek-flash", "DeepSeek-Flash")]
    [InlineData("gpt-6-luna, qwen3.5-plus", "Gpt-6-Luna, Qwen3.5-Plus")]
    [InlineData("openAI+deepseek_V3", "OpenAI+DeepSeek_V3")]
    [InlineData("\u00e9clair-deepseek", "\u00e9clair-DeepSeek")]
    [InlineData("deepseekv3", "Deepseekv3")]
    [InlineData(null, null)]
    [InlineData("", "")]
    public void Formats_ascii_component_initials_and_deepseek_token(string? value, string? expected)
    {
        Assert.Equal(expected, ModelNameFormatter.Format(value));
    }
}
