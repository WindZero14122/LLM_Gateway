using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class DisplayFormattersTests
{
    [Theory]
    [InlineData(0L, "0token")]
    [InlineData(999L, "999token")]
    [InlineData(1_000L, "1Ktoken")]
    [InlineData(32_000L, "32Ktoken")]
    [InlineData(3_200_000L, "3.2Mtoken")]
    [InlineData(100_000_000L, "1亿token")]
    [InlineData(150_000_000L, "1.5亿token")]
    [InlineData(4_200_000_000L, "42亿token")]
    public void Formats_tokens_with_compact_units(long tokens, string expected)
        => Assert.Equal(expected, DisplayFormatters.FormatTokens(tokens));

    [Theory]
    [InlineData(0L, "0 秒")]
    [InlineData(123L, "0.123 秒")]
    [InlineData(1_500L, "1.5 秒")]
    public void Formats_durations_as_seconds(long milliseconds, string expected)
        => Assert.Equal(expected, DisplayFormatters.FormatDurationMilliseconds(milliseconds));

    [Fact]
    public void Formats_unknown_values_without_faking_zero()
    {
        Assert.Equal("未知", DisplayFormatters.FormatTokens(null));
        Assert.Equal("未知", DisplayFormatters.FormatDurationMilliseconds((long?)null));
    }
}
