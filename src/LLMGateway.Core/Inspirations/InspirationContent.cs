namespace LLMGateway.Core.Inspirations;

public sealed record ParsedInspirationContent(string? Title, string Body);

/// <summary>Maps the compact single-box editor format to the stored title/body fields.</summary>
public static class InspirationContent
{
    public static ParsedInspirationContent Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var newline = normalized.IndexOf('\n');
        if (newline < 0)
            return new ParsedInspirationContent(null, normalized.Trim());

        var title = normalized[..newline].Trim();
        var body = normalized[(newline + 1)..].Trim();
        if (title.Length == 0 || body.Length == 0)
            return new ParsedInspirationContent(null, normalized.Trim());

        return new ParsedInspirationContent(title, body);
    }

    public static string Compose(string? title, string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return string.IsNullOrWhiteSpace(title) ? body : title.Trim() + "\n" + body;
    }

    public static bool IsEquivalent(string first, string second)
    {
        var left = Parse(first);
        var right = Parse(second);
        return string.Equals(left.Title, right.Title, StringComparison.Ordinal) &&
               string.Equals(left.Body, right.Body, StringComparison.Ordinal);
    }
}
