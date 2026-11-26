using System.Globalization;

namespace LLMGateway.Core;

/// <summary>
/// Formats values shown in the desktop UI without exposing storage units such
/// as milliseconds or raw token counts to the user.
/// </summary>
public static class DisplayFormatters
{
    public const long HundredMillionTokens = 100_000_000;

    public static string FormatDurationMilliseconds(long? milliseconds, int decimals = 3, string unknown = "未知")
        => milliseconds is { } value
            ? FormatSeconds(value / 1000d, decimals)
            : unknown;

    public static string FormatDurationMilliseconds(double? milliseconds, int decimals = 3, string unknown = "未知")
        => milliseconds is { } value
            ? FormatSeconds(value / 1000d, decimals)
            : unknown;

    public static string FormatCost(decimal? cost, int decimals = 6, string unknown = "成本未知")
        => cost is { } value
            ? $"¥{value.ToString($"F{decimals}", CultureInfo.InvariantCulture)}"
            : unknown;

    public static string FormatTokens(long? tokens, int decimals = 3, string unit = "token", string unknown = "未知")
    {
        if (tokens is not { } value)
        {
            return unknown;
        }

        var magnitude = Math.Abs((double)value);
        var (scaled, magnitudeSuffix) = magnitude switch
        {
            >= HundredMillionTokens => (value / (double)HundredMillionTokens, "亿"),
            >= 1_000_000d => (value / 1_000_000d, "M"),
            >= 1_000d => (value / 1_000d, "K"),
            _ => (value, "")
        };

        return magnitudeSuffix == ""
            ? $"{value.ToString("N0", CultureInfo.InvariantCulture)}{unit}"
            : $"{scaled.ToString($"0.{new string('#', decimals)}", CultureInfo.InvariantCulture)}{magnitudeSuffix}{unit}";
    }

    private static string FormatSeconds(double seconds, int decimals = 3)
        => $"{seconds.ToString($"0.{new string('#', decimals)}", CultureInfo.InvariantCulture)} 秒";
}
