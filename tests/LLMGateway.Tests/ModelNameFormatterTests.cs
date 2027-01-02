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

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    public void Beautification_setting_parses_strictly(string? value, bool expected)
    {
        Assert.Equal(expected, ModelNameBeautificationSettings.Parse(value));
    }

    [Fact]
    public void FormatForStorage_only_formats_when_enabled()
    {
        Assert.Equal("deepseek-flash", ModelNameBeautificationSettings.FormatForStorage("deepseek-flash", enabled: false));
        Assert.Equal("DeepSeek-Flash", ModelNameBeautificationSettings.FormatForStorage("deepseek-flash", enabled: true));
    }

    [Fact]
    public void ApplyToggleToExisting_beautifies_and_restores_only_unmodified_auto_formatted_names()
    {
        Assert.Equal("DeepSeek-Flash", ModelNameBeautificationSettings.ApplyToggleToExisting("deepseek-flash", "deepseek-flash", enabled: true));
        Assert.Equal("deepseek-flash", ModelNameBeautificationSettings.ApplyToggleToExisting("DeepSeek-Flash", "deepseek-flash", enabled: false));
        Assert.Equal("My Custom Name", ModelNameBeautificationSettings.ApplyToggleToExisting("My Custom Name", "deepseek-flash", enabled: false));
        Assert.Equal("Catalog Name", ModelNameBeautificationSettings.ApplyToggleToExisting("Catalog Name", "deepseek-flash", enabled: false));
        Assert.Equal("deepseek-flash", ModelNameBeautificationSettings.ApplyToggleToExisting("deepseek-flash", "deepseek-flash", enabled: false));
    }
}
