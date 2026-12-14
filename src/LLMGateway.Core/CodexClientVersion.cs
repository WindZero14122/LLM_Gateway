using System.Text.RegularExpressions;

namespace LLMGateway.Core;

/// <summary>Validates only a concrete Codex version, never arbitrary HTTP headers.</summary>
public static partial class CodexClientVersion
{
    [GeneratedRegex(@"\A(?:0|[1-9][0-9]{0,5})\.(?:0|[1-9][0-9]{0,5})\.(?:0|[1-9][0-9]{0,5})(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex VersionPattern();

    public static string? Normalize(string? value) =>
        value is { Length: > 0 and <= 64 } && VersionPattern().IsMatch(value) ? value : null;

    public static string? ParseCliOutput(string? output)
    {
        const string Prefix = "codex-cli ";
        var line = output?.Trim();
        return line is not null && line.StartsWith(Prefix, StringComparison.Ordinal)
            ? Normalize(line[Prefix.Length..]) : null;
    }
}
