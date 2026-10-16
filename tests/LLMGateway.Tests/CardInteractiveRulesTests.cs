using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class CardInteractiveRulesTests
{
    [Theory]
    [InlineData("ComboBox", true)]
    [InlineData("ToggleSwitch", true)]
    [InlineData("Button", true)]
    [InlineData("ToggleButton", true)]
    [InlineData("RepeatButton", true)]
    [InlineData("ButtonBase", true)]
    [InlineData("TextBox", true)]
    [InlineData("HyperlinkButton", true)]
    [InlineData("DropDownButton", true)]
    [InlineData("SplitButton", true)]
    [InlineData("TextBlock", false)]
    [InlineData("Border", false)]
    [InlineData("Grid", false)]
    [InlineData("StackPanel", false)]
    [InlineData("FontIcon", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsInteractiveControlTypeName_identifies_interactive_controls(string? typeName, bool expected)
    {
        Assert.Equal(expected, CardInteractiveRules.IsInteractiveControlTypeName(typeName));
    }

    [Fact]
    public void ShouldBlockCardTap_returns_true_when_ancestor_has_interactive_control()
    {
        // 模拟从 ComboBox 内部的 DropDownGlyph (FontIcon) 点击冒泡出来的祖先类型链
        var ancestorsFromDropDownGlyph = new[] { "FontIcon", "Grid", "Border", "ComboBox", "StackPanel", "Border" };
        Assert.True(CardInteractiveRules.ShouldBlockCardTap(ancestorsFromDropDownGlyph));

        // 模拟从 ComboBox 内部的 ContentPresenter / TextBlock 点击冒泡出来的祖先类型链
        var ancestorsFromContentPresenter = new[] { "TextBlock", "ContentPresenter", "ComboBox", "StackPanel", "Border" };
        Assert.True(CardInteractiveRules.ShouldBlockCardTap(ancestorsFromContentPresenter));

        // 模拟从 ToggleSwitch 点击冒泡出来的祖先类型链
        var ancestorsFromToggleSwitch = new[] { "Thumb", "Grid", "ToggleSwitch", "StackPanel", "Border" };
        Assert.True(CardInteractiveRules.ShouldBlockCardTap(ancestorsFromToggleSwitch));
    }

    [Fact]
    public void ShouldBlockCardTap_returns_false_when_clicking_card_background_or_text()
    {
        // 模拟点击卡片自身的说明文字
        var ancestorsFromHintText = new[] { "TextBlock", "StackPanel", "Border" };
        Assert.False(CardInteractiveRules.ShouldBlockCardTap(ancestorsFromHintText));

        // 模拟直接点击卡片 Border
        var ancestorsFromCardBorder = new[] { "Border" };
        Assert.False(CardInteractiveRules.ShouldBlockCardTap(ancestorsFromCardBorder));
    }
}
