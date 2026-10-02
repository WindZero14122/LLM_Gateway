using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class UIModelRulesTests
{
    [Theory]
    [InlineData(1, true, 1)]
    [InlineData(30, true, 30)]
    [InlineData(1.5, false, 0)]
    [InlineData(0, false, 0)]
    [InlineData(double.NaN, false, 0)]
    [InlineData(double.PositiveInfinity, false, 0)]
    public void Timeout_must_be_a_finite_positive_whole_number(double input, bool expectedValid, int expectedSeconds)
    {
        var valid = RacePoolUiRules.TryGetPositiveWholeSeconds(input, out var seconds);
        Assert.Equal(expectedValid, valid);
        Assert.Equal(expectedSeconds, seconds);
    }

    [Fact]
    public void Member_ids_cannot_repeat_between_competition_and_fallback_groups()
    {
        Assert.True(RacePoolUiRules.HasUniqueMemberIds([new[] { "a" }, new[] { "b" }]));
        Assert.False(RacePoolUiRules.HasUniqueMemberIds([new[] { "a" }, new[] { "A" }]));
        Assert.False(RacePoolUiRules.HasUniqueMemberIds([new[] { "" }, Array.Empty<string>()]));
    }
}
