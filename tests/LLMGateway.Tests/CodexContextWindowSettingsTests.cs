using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexContextWindowSettingsTests
{
    [Fact]
    public void Missing_settings_default_to_disabled_with_a_400k_selection()
    {
        Assert.Equal(new CodexContextWindowSettings(), CodexContextWindowSettings.FromSettings(new Dictionary<string, string?>()));
        Assert.False(new CodexContextWindowSettings().Enabled);
        Assert.Equal(400_000, new CodexContextWindowSettings().TokenCount);
        Assert.Equal(1_024_000, new CodexContextWindowSettings().Resolve(1_024_000));
    }

    [Fact]
    public void Options_reuse_editor_tiers_from_128k_through_1024k()
    {
        Assert.Equal(new[] { 128_000, 200_000, 256_000, 273_000, 372_000, 400_000, 512_000, 1_024_000 },
            CodexContextWindowSettings.Options.Select(static option => option.TokenCount));
        Assert.All(CodexContextWindowSettings.Options,
            option => Assert.Same(ModelContextWindowTiers.Options.Single(tier => tier.TokenCount == option.TokenCount), option));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("True", false)]
    [InlineData("TRUE", false)]
    [InlineData(" true", false)]
    [InlineData("true ", false)]
    [InlineData("1", false)]
    [InlineData(null, false)]
    public void Enablement_requires_an_exact_true_value(string? value, bool expected)
    {
        var settings = CodexContextWindowSettings.FromSettings(new Dictionary<string, string?>
        {
            [CodexContextWindowSettings.EnabledSettingKey] = value
        });
        Assert.Equal(expected, settings.Enabled);
    }

    [Theory]
    [InlineData("128000", 128_000)]
    [InlineData("273000", 273_000)]
    [InlineData("372000", 372_000)]
    [InlineData("1024000", 1_024_000)]
    [InlineData(null, 400_000)]
    [InlineData("", 400_000)]
    [InlineData("32000", 400_000)]
    [InlineData("123456", 400_000)]
    [InlineData("2048000", 400_000)]
    [InlineData("400,000", 400_000)]
    [InlineData(" 128000", 400_000)]
    [InlineData("128000 ", 400_000)]
    [InlineData("+128000", 400_000)]
    [InlineData("-128000", 400_000)]
    [InlineData("128k", 400_000)]
    [InlineData("99999999999999", 400_000)]
    public void Token_selection_requires_an_invariant_integer_from_the_supported_tiers(string? value, int expected)
    {
        var settings = CodexContextWindowSettings.FromSettings(new Dictionary<string, string?>
        {
            [CodexContextWindowSettings.TokenCountSettingKey] = value
        });
        Assert.Equal(expected, settings.TokenCount);
    }

    [Theory]
    [InlineData(false, 400_000, 1_024_000, 1_024_000)]
    [InlineData(true, 400_000, 1_024_000, 400_000)]
    [InlineData(true, 400_000, 32_000, 32_000)]
    [InlineData(true, 273_000, 512_000, 273_000)]
    [InlineData(true, 1_024_000, 512_000, 512_000)]
    public void Resolve_caps_large_windows_and_preserves_smaller_model_limits(bool enabled, int selected, int actual, int expected)
        => Assert.Equal(expected, new CodexContextWindowSettings(enabled, selected).Resolve(actual));
}
