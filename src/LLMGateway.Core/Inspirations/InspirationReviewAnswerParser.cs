using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace LLMGateway.Core.Inspirations;

public readonly record struct InspirationReviewAnswer(string Text, InspirationPriority? Priority);

public readonly record struct InspirationReviewValidation(
    bool IsValid,
    InspirationReviewAnswer Answer,
    string? Error);

public static class InspirationReviewAnswerParser
{
    private static readonly Regex HtmlTag = new(
        @"</?(?:html|head|body|div|span|p|br|hr|img|a|ul|ol|li|table|thead|tbody|tr|td|th|h[1-6]|strong|em|b|i|script|style|section|article|header|footer|svg|math)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PairedXmlTag = new(
        @"<([A-Za-z][\w:.-]*)\b[^>]*>\s*[^<]*\s*</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex BbCodeTag = new(
        @"\[/?(?:b|i|u|s|url|img|quote|code|color|size|center|left|right)(?:=[^\]]*)?\]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MarkdownHeading = new(
        @"(?m)^##\s+(可行性|实施注意|优化提示词)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static InspirationReviewAnswer Parse(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var jsonText = answer.Trim();
        if (jsonText.StartsWith("```", StringComparison.Ordinal))
        {
            var newline = jsonText.IndexOf('\n');
            var endFence = jsonText.LastIndexOf("```", StringComparison.Ordinal);
            if (newline >= 0 && endFence > newline)
                jsonText = jsonText[(newline + 1)..endFence].Trim();
        }

        try
        {
            using var document = JsonDocument.Parse(jsonText);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(answer, null);

            var text = root.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.String
                ? review.GetString()
                : null;
            var priorityElement = root.TryGetProperty("priority", out var directPriority)
                ? directPriority
                : root.TryGetProperty("suggested_priority", out var legacyPriority)
                    ? legacyPriority
                    : default;
            var priority = ParsePriority(priorityElement);
            return new(text ?? answer, priority);
        }
        catch (JsonException)
        {
            return new(answer, null);
        }
    }

    /// <summary>
    /// Validates a newly generated review. Unlike <see cref="Parse"/>, this rejects
    /// malformed or legacy-shaped answers instead of silently treating them as reviews.
    /// </summary>
    public static InspirationReviewValidation ParseStrict(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);

        JsonDocument document;
        try
        {
            // Deliberately parse the full response: generated answers must be plain JSON,
            // without the Markdown fences accepted by the legacy parser.
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return Invalid("评审结果不是纯 JSON 对象。");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Invalid("评审结果必须是 JSON 对象。");

            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != 2 || properties.Count(property => property.NameEquals("review")) != 1 ||
                properties.Count(property => property.NameEquals("priority")) != 1)
                return Invalid("评审 JSON 必须且只能包含 review 与 priority 字段。");

            var review = root.GetProperty("review");
            if (review.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(review.GetString()))
                return Invalid("review 必须是非空 Markdown 字符串。");

            var priorityElement = root.GetProperty("priority");
            var priorityText = priorityElement.ValueKind == JsonValueKind.String
                ? priorityElement.GetString()
                : null;
            if (priorityText is not ("P0" or "P1" or "P2" or "P3") ||
                !Enum.TryParse<InspirationPriority>(priorityText, ignoreCase: false, out var priority))
                return Invalid("priority 必须是 P0、P1、P2 或 P3。");

            var markdown = review.GetString()!;
            var outsideCode = RemoveFencedCode(markdown);
            if (!HasRequiredMarkdownHeadings(outsideCode))
                return Invalid("review 必须按顺序包含 ## 可行性、## 实施注意、## 优化提示词 三个 Markdown 标题。");

            var outsideInlineCode = RemoveInlineCodeSpans(outsideCode);
            if (HtmlTag.IsMatch(outsideInlineCode) || PairedXmlTag.IsMatch(outsideInlineCode) ||
                BbCodeTag.IsMatch(outsideInlineCode))
                return Invalid("review 正文必须使用 Markdown；HTML、XML 和 BBCode 示例请放入 Markdown 代码围栏。");

            return new(true, new InspirationReviewAnswer(markdown, priority), null);
        }
    }

    private static bool HasRequiredMarkdownHeadings(string markdown)
    {
        var headings = MarkdownHeading.Matches(markdown)
            .Select(match => (Name: match.Groups[1].Value, Index: match.Index))
            .ToArray();
        return headings.Length == 3 &&
               headings[0].Name == "可行性" &&
               headings[1].Name == "实施注意" &&
               headings[2].Name == "优化提示词";
    }

    private static string RemoveFencedCode(string markdown)
    {
        var visible = new List<string>();
        char fenceCharacter = '\0';
        var fenceLength = 0;

        foreach (var line in markdown.Split('\n'))
        {
            var trimmed = line.TrimStart();
            var markerLength = 0;
            var markerCharacter = '\0';
            if (trimmed.Length > 0 && trimmed[0] is '`' or '~')
            {
                markerCharacter = trimmed[0];
                while (markerLength < trimmed.Length && trimmed[markerLength] == markerCharacter)
                    markerLength++;
            }

            if (fenceCharacter == '\0')
            {
                if (markerLength >= 3)
                {
                    fenceCharacter = markerCharacter;
                    fenceLength = markerLength;
                }
                else
                {
                    visible.Add(line);
                }
            }
            else if (markerCharacter == fenceCharacter && markerLength >= fenceLength &&
                     string.IsNullOrWhiteSpace(trimmed[markerLength..]))
            {
                fenceCharacter = '\0';
                fenceLength = 0;
            }
        }

        return string.Join('\n', visible);
    }

    private static string RemoveInlineCodeSpans(string markdown)
    {
        var result = new StringBuilder(markdown.Length);
        for (var index = 0; index < markdown.Length;)
        {
            if (markdown[index] != '`' || IsEscaped(markdown, index))
            {
                result.Append(markdown[index++]);
                continue;
            }

            var delimiterLength = CountRun(markdown, index, '`');
            var closingIndex = FindInlineCodeClosingDelimiter(markdown, index + delimiterLength, delimiterLength);
            if (closingIndex < 0)
            {
                result.Append(markdown, index, delimiterLength);
                index += delimiterLength;
                continue;
            }

            // A matched Markdown code span is an example, not prose written in another markup language.
            index = closingIndex + delimiterLength;
        }

        return result.ToString();
    }

    private static int FindInlineCodeClosingDelimiter(string markdown, int start, int delimiterLength)
    {
        for (var index = start; index < markdown.Length;)
        {
            if (markdown[index] != '`')
            {
                index++;
                continue;
            }

            var runLength = CountRun(markdown, index, '`');
            if (runLength == delimiterLength && !IsEscaped(markdown, index))
                return index;
            index += runLength;
        }

        return -1;
    }

    private static int CountRun(string value, int start, char character)
    {
        var end = start;
        while (end < value.Length && value[end] == character)
            end++;
        return end - start;
    }

    private static bool IsEscaped(string value, int index)
    {
        var backslashes = 0;
        for (var cursor = index - 1; cursor >= 0 && value[cursor] == '\\'; cursor--)
            backslashes++;
        return backslashes % 2 == 1;
    }

    private static InspirationReviewValidation Invalid(string error) =>
        new(false, new InspirationReviewAnswer(string.Empty, null), error);

    private static InspirationPriority? ParsePriority(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String ||
            !Enum.TryParse<InspirationPriority>(element.GetString(), ignoreCase: true, out var parsed) ||
            !Enum.IsDefined(parsed))
            return null;

        return parsed;
    }
}
