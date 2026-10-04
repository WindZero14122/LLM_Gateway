using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLMGateway.Core;

/// <summary>
/// Common TOML splitting, joining, line scanning, escaping, and hashing utilities
/// used by Codex configuration editors to ensure 100% consistent TOML processing.
/// </summary>
internal static class CodexTomlUtility
{
    public static List<string> Split(string text, out string newline, out bool finalNewline)
    {
        var hasCrLf = text.Contains("\r\n", StringComparison.Ordinal);
        var withoutCrLf = text.Replace("\r\n", string.Empty, StringComparison.Ordinal);
        var hasBareLf = withoutCrLf.Contains('\n');
        var hasBareCr = withoutCrLf.Contains('\r');
        if ((hasCrLf && (hasBareLf || hasBareCr)) || (hasBareLf && hasBareCr))
            throw new InvalidOperationException("Mixed TOML line endings prevent safe Codex config editing.");
        newline = hasCrLf
            ? "\r\n"
            : text.Contains('\r') ? "\r" : "\n";
        finalNewline = text.EndsWith('\n') || text.EndsWith('\r');
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').ToList();
        if (finalNewline && lines.Count > 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    public static string Join(IEnumerable<string> lines, string newline, bool finalNewline) =>
        string.Join(newline, lines) + (finalNewline ? newline : string.Empty);

    public static string QuoteTomlString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (character < 0x20 || character == 0x7f) builder.Append("\\u").Append(((int)character).ToString("x4"));
                    else builder.Append(character);
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    public static void ScanTomlLine(string line, ref MultilineString multiline, ref int arrayDepth)
    {
        for (var index = 0; index < line.Length;)
        {
            if (multiline != MultilineString.None)
            {
                var delimiter = multiline == MultilineString.Basic ? "\"\"\"" : "'''";
                if (line.AsSpan(index).StartsWith(delimiter, StringComparison.Ordinal))
                {
                    if (multiline == MultilineString.Basic && IsEscaped(line, index))
                    {
                        index += 3;
                        continue;
                    }
                    if (HasLongQuoteRun(line, index, delimiter[0]))
                        throw new InvalidOperationException("A complex TOML multiline delimiter prevents safe Codex config editing.");
                    multiline = MultilineString.None;
                    index += 3;
                    continue;
                }
                index++;
                continue;
            }

            var current = line[index];
            if (current == '#') return;
            if (current is '"' or '\'')
            {
                var delimiter = current == '"' ? "\"\"\"" : "'''";
                if (line.AsSpan(index).StartsWith(delimiter, StringComparison.Ordinal))
                {
                    multiline = current == '"' ? MultilineString.Basic : MultilineString.Literal;
                    index += 3;
                    continue;
                }

                var start = index++;
                var closed = false;
                while (index < line.Length)
                {
                    if (current == '"' && line[index] == '\\')
                    {
                        index = Math.Min(line.Length, index + 2);
                        continue;
                    }
                    if (line[index++] == current)
                    {
                        closed = true;
                        break;
                    }
                }
                if (!closed)
                    throw new InvalidOperationException($"An unterminated TOML string on line {start + 1} prevents safe Codex config editing.");
                continue;
            }
            if (current == '[') arrayDepth++;
            else if (current == ']')
            {
                arrayDepth--;
                if (arrayDepth < 0)
                    throw new InvalidOperationException("An unbalanced TOML array prevents safe Codex config editing.");
            }
            index++;
        }
    }

    public static void EnsureClosedTomlDocument(MultilineString multiline, int arrayDepth)
    {
        if (multiline != MultilineString.None || arrayDepth != 0)
            throw new InvalidOperationException("An unterminated TOML string or array prevents safe Codex config editing.");
    }

    public static string HashLines(IEnumerable<string> lines) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));

    public static string? ReadTomlStringValue(string line, Regex settingRegex, string expectedKey)
    {
        var match = settingRegex.Match(line);
        if (!match.Success || NormalizeKey(match.Groups["key"].Value) != expectedKey) return null;
        var value = line[(match.Length)..].TrimStart();
        if (value.Length < 2) return null;
        if (value[0] == '\'')
        {
            var closing = value.IndexOf('\'', 1);
            if (closing <= 0) return null;
            var suffix = value[(closing + 1)..].TrimStart();
            return suffix.Length == 0 || suffix.StartsWith('#') ? value[1..closing] : null;
        }
        if (value[0] != '"') return null;
        var escaped = false;
        for (var index = 1; index < value.Length; index++)
        {
            if (value[index] == '"' && !escaped)
            {
                var suffix = value[(index + 1)..].TrimStart();
                if (suffix.Length > 0 && !suffix.StartsWith('#')) return null;
                try { return JsonSerializer.Deserialize<string>(value[..(index + 1)]); }
                catch (JsonException) { return null; }
            }
            if (value[index] == '\\' && !escaped) escaped = true;
            else escaped = false;
        }
        return null;
    }

    public static string NormalizeKey(string key) => key.Trim('"', '\'');

    private static bool IsEscaped(string line, int quoteIndex)
    {
        var backslashes = 0;
        for (var index = quoteIndex - 1; index >= 0 && line[index] == '\\'; index--) backslashes++;
        return (backslashes & 1) != 0;
    }

    private static bool HasLongQuoteRun(string line, int start, char quote)
    {
        var end = start;
        while (end < line.Length && line[end] == quote) end++;
        return end - start > 3;
    }
}

internal enum MultilineString
{
    None,
    Basic,
    Literal,
}
