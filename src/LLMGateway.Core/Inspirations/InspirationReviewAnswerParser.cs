using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace LLMGateway.Core.Inspirations;

public readonly record struct InspirationReviewAnswer(string Text, InspirationPriority? Priority);

public readonly record struct InspirationReviewValidation(
    bool IsValid,
    InspirationReviewAnswer Answer,
    string? Error);

public readonly record struct InspirationPriorityValidation(
    bool IsValid,
    InspirationPriority? Priority,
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

    private static readonly Regex PriorityJsonPattern = new(
        @"\{[^{}]*""(?:priority|suggested_priority)""\s*:\s*""(P[0-3])""[^{}]*\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PriorityPlainPattern = new(
        @"\b(P[0-3])\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Robust priority parser designed for general-purpose LLM outputs.
    /// Handles markdown fences, extra fields (such as 'reason'), and extracts valid priorities.
    /// </summary>
    public static InspirationPriorityValidation ParsePriorityLlm(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var trimmed = answer.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return new(false, null, "优先级结果为空。");

        // 1. 剥离 Markdown 代码块
        var candidate = trimmed;
        if (candidate.StartsWith("`", StringComparison.Ordinal))
        {
            var newline = candidate.IndexOf('\n');
            var endFence = candidate.LastIndexOf("`", StringComparison.Ordinal);
            if (newline >= 0 && endFence > newline)
                candidate = candidate[(newline + 1)..endFence].Trim();
        }

        // 2. 尝试标准 JSON 对象解析
        try
        {
            using var document = JsonDocument.Parse(candidate);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var priorityElem = root.TryGetProperty("priority", out var p)
                    ? p
                    : root.TryGetProperty("suggested_priority", out var sp)
                        ? sp
                        : default;

                if (priorityElem.ValueKind == JsonValueKind.String)
                {
                    var text = priorityElem.GetString()?.Trim();
                    if (text is not null && Enum.TryParse<InspirationPriority>(text, ignoreCase: true, out var priority) && Enum.IsDefined(priority))
                    {
                        return new(true, priority, null);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // 继续向下尝试正则与局部提取
        }

        // 3. 尝试从混合文本中匹配嵌入的 JSON 块
        var jsonMatch = PriorityJsonPattern.Match(trimmed);
        if (jsonMatch.Success)
        {
            var matchedText = jsonMatch.Groups[1].Value.Trim();
            if (Enum.TryParse<InspirationPriority>(matchedText, ignoreCase: true, out var matchedPriority) && Enum.IsDefined(matchedPriority))
                return new(true, matchedPriority, null);
        }

        // 4. 尝试提取明显的单项优先级标识
        var plainMatch = PriorityPlainPattern.Match(trimmed);
        if (plainMatch.Success)
        {
            var matchedText = plainMatch.Groups[1].Value.Trim();
            if (Enum.TryParse<InspirationPriority>(matchedText, ignoreCase: true, out var matchedPriority) && Enum.IsDefined(matchedPriority))
                return new(true, matchedPriority, null);
        }

        return new(false, null, "未能从普通模型的输出中识别出有效的 P0、P1、P2 或 P3 优先级。");
    }

    public static InspirationPriorityValidation ParsePriorityStrict(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (string.IsNullOrWhiteSpace(answer))
            return new(false, null, "优先级结果为空。");

        try
        {
            using var document = JsonDocument.Parse(answer);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("priority", out var value) || value.ValueKind != JsonValueKind.String)
                return new(false, null, "优先级结果必须是仅包含 priority 字段的 JSON 对象。");

            var text = value.GetString();
            if (text is not ("P0" or "P1" or "P2" or "P3") ||
                !Enum.TryParse<InspirationPriority>(text, ignoreCase: false, out var priority))
                return new(false, null, "priority 必须是 P0、P1、P2 或 P3。");

            return new(true, priority, null);
        }
        catch (JsonException)
        {
            return new(false, null, "优先级结果不是可解析的 JSON 对象。");
        }
    }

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

        var trimmed = answer.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return Invalid("评审结果为空。");

        // 1. 先尝试剥离外层代码围栏
        var jsonCandidate = trimmed;
        if (jsonCandidate.StartsWith("`", StringComparison.Ordinal))
        {
            var newline = jsonCandidate.IndexOf('\n');
            var endFence = jsonCandidate.LastIndexOf("`", StringComparison.Ordinal);
            if (newline >= 0 && endFence > newline)
            {
                jsonCandidate = jsonCandidate[(newline + 1)..endFence].Trim();
            }
        }

        // 2. 尝试从前后带有文本的回答中定位最外层的 { ... } JSON 结构
        if (!jsonCandidate.StartsWith('{'))
        {
            var firstBrace = jsonCandidate.IndexOf('{');
            var lastBrace = jsonCandidate.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                jsonCandidate = jsonCandidate[firstBrace..(lastBrace + 1)].Trim();
            }
        }

        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(jsonCandidate);
        }
        catch (JsonException)
        {
            // 如果无法按 JSON 解析，但文本非空，检查是否是直接输出的纯 Markdown 评审
            if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith('{'))
            {
                return new(true, new InspirationReviewAnswer(trimmed, null), null);
            }
            return Invalid("评审结果不是可解析的 JSON 对象。");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Invalid("评审结果必须是 JSON 对象。");
            }

            string? reviewText = null;
            if (root.TryGetProperty("review", out var reviewProp) && reviewProp.ValueKind == JsonValueKind.String)
            {
                reviewText = reviewProp.GetString();
            }
            else if (root.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                reviewText = contentProp.GetString();
            }

            if (string.IsNullOrWhiteSpace(reviewText))
            {
                return Invalid("review 必须是非空 Markdown 字符串。");
            }

            InspirationPriority? priority = null;
            var priorityElement = root.TryGetProperty("priority", out var directPriority)
                ? directPriority
                : root.TryGetProperty("suggested_priority", out var legacyPriority)
                    ? legacyPriority
                    : default;

            if (priorityElement.ValueKind == JsonValueKind.String)
            {
                var priorityStr = priorityElement.GetString()?.Trim();
                if (priorityStr is "P0" or "P1" or "P2" or "P3" &&
                    Enum.TryParse<InspirationPriority>(priorityStr, ignoreCase: false, out var parsedPriority))
                {
                    priority = parsedPriority;
                }
            }

            return new(true, new InspirationReviewAnswer(reviewText, priority), null);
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
