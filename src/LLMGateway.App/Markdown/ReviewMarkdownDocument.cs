using System;
using System.Collections.Generic;
using System.Linq;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LLMGateway.App.Markdown;

public enum ReviewMarkdownParagraphKind
{
    Body,
    Heading,
    Code,
    Quote,
    Separator
}

public sealed record ReviewMarkdownSpan(
    string Text,
    bool Bold = false,
    bool Italic = false,
    bool Code = false,
    bool Strikethrough = false,
    Uri? Link = null);

public sealed record ReviewMarkdownParagraph(
    ReviewMarkdownParagraphKind Kind,
    IReadOnlyList<ReviewMarkdownSpan> Spans,
    int Indent = 0,
    string? Marker = null,
    int HeadingLevel = 0);

public sealed record ReviewMarkdownDocument(
    string Source,
    IReadOnlyList<ReviewMarkdownParagraph> Paragraphs)
{
    private const int MaxCharacters = 64 * 1024;
    private const int MaxDepth = 32;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
        .DisableHtml()
        .Build();

    public static ReviewMarkdownDocument Parse(string? markdown)
    {
        var source = markdown ?? string.Empty;
        if (source.Length > MaxCharacters)
        {
            return PlainText(source);
        }

        if (HasExcessiveListIndent(source))
        {
            return PlainText(source);
        }

        try
        {
            var document = Markdig.Markdown.Parse(source, Pipeline);
            var paragraphs = new List<ReviewMarkdownParagraph>();
            AppendBlocks(document, paragraphs, source, 0, null, 0);
            return new ReviewMarkdownDocument(source, paragraphs.AsReadOnly());
        }
        catch (MarkdownDepthLimitException)
        {
            return PlainText(source);
        }
    }

    private static void AppendBlocks(
        ContainerBlock blocks,
        List<ReviewMarkdownParagraph> output,
        string source,
        int depth,
        string? marker,
        int indent)
    {
        EnsureDepth(depth);
        foreach (var block in blocks)
        {
            AppendBlock(block, output, source, depth, marker, indent);
            marker = null;
        }
    }

    private static void AppendBlock(Block block, List<ReviewMarkdownParagraph> output,
        string source, int depth, string? marker, int indent)
    {
        EnsureDepth(depth);
        switch (block)
        {
                case HeadingBlock heading:
                    AddInlineParagraph(heading.Inline, ReviewMarkdownParagraphKind.Heading,
                        output, source, indent, marker, heading.Level, depth + 1);
                    break;
                case ParagraphBlock paragraph:
                    var spans = ReadInlines(paragraph.Inline, depth + 1);
                    AppendParagraphLines(spans, output, indent, marker);
                    marker = null;
                    break;
                case FencedCodeBlock fencedCode:
                    AddCode(fencedCode, output, indent, marker);
                    marker = null;
                    break;
                case CodeBlock code:
                    AddCode(code, output, indent, marker);
                    marker = null;
                    break;
                case QuoteBlock quote:
                    var quoted = new List<ReviewMarkdownParagraph>();
                    AppendBlocks(quote, quoted, source, depth + 1, null, indent + 1);
                    output.AddRange(quoted.Select(paragraph =>
                        paragraph.Kind == ReviewMarkdownParagraphKind.Body
                            ? paragraph with { Kind = ReviewMarkdownParagraphKind.Quote }
                            : paragraph));
                    marker = null;
                    break;
                case ListBlock list:
                    EnsureDepth(depth + 1);
                    var itemNumber = int.TryParse(list.OrderedStart ?? list.DefaultOrderedStart,
                        out var orderedStart) ? orderedStart : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var itemMarker = list.IsOrdered
                            ? $"{itemNumber++}{list.OrderedDelimiter}"
                            : list.BulletType.ToString();
                        AppendListItem(item, output, source, depth + 2, itemMarker, indent + 1);
                    }
                    break;
                case ThematicBreakBlock:
                    output.Add(new ReviewMarkdownParagraph(
                        ReviewMarkdownParagraphKind.Separator,
                        Array.Empty<ReviewMarkdownSpan>(), indent, marker));
                    break;
                default:
                    // Keep unsupported block constructs visible as source text; never render HTML.
                    var raw = GetSourceSlice(block, source);
                    if (raw.Length > 0)
                    {
                        output.Add(new ReviewMarkdownParagraph(
                            ReviewMarkdownParagraphKind.Body,
                            new[] { new ReviewMarkdownSpan(raw) }, indent, marker));
                    }
                    break;
        }
    }

    private static void AppendListItem(
        ListItemBlock item,
        List<ReviewMarkdownParagraph> output,
        string source,
        int depth,
        string marker,
        int indent)
    {
        EnsureDepth(depth);
        var first = true;
        foreach (var block in item)
        {
            if (block is ListBlock nested)
            {
                AppendBlock(nested, output, source, depth + 1, null, indent);
                continue;
            }

            AppendBlock(block, output, source, depth + 1, first ? marker : null, indent);
            first = false;
        }
    }

    private static void AddInlineParagraph(
        ContainerInline? inline,
        ReviewMarkdownParagraphKind kind,
        List<ReviewMarkdownParagraph> output,
        string source,
        int indent,
        string? marker,
        int headingLevel,
        int depth)
    {
        output.Add(new ReviewMarkdownParagraph(kind,
            ReadInlines(inline, depth).AsReadOnly(), indent, marker, headingLevel));
    }

    private static List<ReviewMarkdownSpan> ReadInlines(ContainerInline? container, int depth)
    {
        EnsureDepth(depth);
        var spans = new List<ReviewMarkdownSpan>();
        if (container is null)
        {
            return spans;
        }

        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    AppendSpan(spans, literal.Content.ToString());
                    break;
                case CodeInline code:
                    AppendSpan(spans, code.Content ?? string.Empty, code: true);
                    break;
                case LineBreakInline:
                    AppendSpan(spans, "\n");
                    break;
                case AutolinkInline autolink:
                    AppendSpan(spans, autolink.Url,
                        link: autolink.IsEmail ? null : GetSafeLink(autolink.Url));
                    break;
                case LinkInline link when link.IsImage:
                    // Images are represented only by their harmless textual alt label.
                    AppendSpans(spans, ReadInlines(link, depth + 1));
                    break;
                case LinkInline link:
                    var safeUri = GetSafeLink(link.Url);
                    AppendSpans(spans, ReadInlines(link, depth + 1), safeUri);
                    break;
                case EmphasisInline emphasis:
                    var isStrikethrough = emphasis.DelimiterChar == '~';
                    AppendSpans(spans, ReadInlines(emphasis, depth + 1), null,
                        !isStrikethrough && emphasis.DelimiterCount >= 2,
                        !isStrikethrough && emphasis.DelimiterCount % 2 == 1,
                        isStrikethrough && emphasis.DelimiterCount >= 2);
                    break;
                case HtmlInline html:
                    AppendSpan(spans, html.Tag);
                    break;
                case HtmlEntityInline entity:
                    AppendSpan(spans, entity.Transcoded.ToString());
                    break;
                default:
                    if (inline is ContainerInline nested)
                    {
                        AppendSpans(spans, ReadInlines(nested, depth + 1));
                    }
                    else
                    {
                        AppendSpan(spans, inline.ToString() ?? string.Empty);
                    }
                    break;
            }
        }

        return spans;
    }

    private static void AppendParagraphLines(
        IReadOnlyList<ReviewMarkdownSpan> spans,
        List<ReviewMarkdownParagraph> output,
        int indent,
        string? marker)
    {
        var lines = new List<List<ReviewMarkdownSpan>> { new() };
        foreach (var span in spans)
        {
            var parts = span.Text.Split('\n');
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length > 0)
                {
                    lines[^1].Add(span with { Text = parts[i] });
                }
                if (i < parts.Length - 1)
                {
                    lines.Add(new List<ReviewMarkdownSpan>());
                }
            }
        }

        var body = new List<ReviewMarkdownSpan>();
        var currentMarker = marker;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var text = string.Concat(line.Select(span => span.Text));
            if (text is "【可行性】" or "【实施注意】" or "【优化提示词】")
            {
                FlushBody();
                output.Add(new ReviewMarkdownParagraph(
                    ReviewMarkdownParagraphKind.Heading, line.AsReadOnly(), indent, currentMarker, 3));
                currentMarker = null;
                continue;
            }

            body.AddRange(line);
            if (i < lines.Count - 1)
            {
                body.Add(new ReviewMarkdownSpan("\n"));
            }
        }

        FlushBody();

        void FlushBody()
        {
            if (body.Count == 0)
            {
                return;
            }

            output.Add(new ReviewMarkdownParagraph(
                ReviewMarkdownParagraphKind.Body, body.AsReadOnly(), indent, currentMarker));
            body = new List<ReviewMarkdownSpan>();
            currentMarker = null;
        }
    }

    private static void AppendSpans(
        List<ReviewMarkdownSpan> destination,
        IEnumerable<ReviewMarkdownSpan> source,
        Uri? link = null,
        bool bold = false,
        bool italic = false,
        bool strike = false)
    {
        foreach (var span in source)
        {
            destination.Add(span with
            {
                Bold = span.Bold || bold,
                Italic = span.Italic || italic,
                Strikethrough = span.Strikethrough || strike,
                Link = link ?? span.Link
            });
        }
    }

    private static void AppendSpan(List<ReviewMarkdownSpan> spans, string text, bool code = false, Uri? link = null)
    {
        if (text.Length > 0)
        {
            spans.Add(new ReviewMarkdownSpan(text, Code: code, Link: link));
        }
    }

    private static Uri? GetSafeLink(string? destination)
    {
        if (string.IsNullOrEmpty(destination) || destination.Any(char.IsControl) ||
            !Uri.TryCreate(destination, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return uri;
    }

    private static void AddCode(CodeBlock block, List<ReviewMarkdownParagraph> output, int indent, string? marker)
    {
        var contents = block.Lines.ToString();
        output.Add(new ReviewMarkdownParagraph(ReviewMarkdownParagraphKind.Code,
            contents.Length == 0 ? Array.Empty<ReviewMarkdownSpan>() : new[] { new ReviewMarkdownSpan(contents) },
            indent, marker));
    }

    private static string GetSourceSlice(Block block, string source)
    {
        var span = block.Span;
        return span.Start >= 0 && span.End >= span.Start && span.End < source.Length
            ? source.Substring(span.Start, span.Length)
            : string.Empty;
    }

    private static ReviewMarkdownDocument PlainText(string source) =>
        new(source, source.Length == 0
            ? Array.Empty<ReviewMarkdownParagraph>()
            : new[] { new ReviewMarkdownParagraph(ReviewMarkdownParagraphKind.Body,
                new[] { new ReviewMarkdownSpan(source) }) });

    private static bool HasExcessiveListIndent(string source)
    {
        foreach (var line in source.Split('\n'))
        {
            var index = 0;
            var indentColumns = 0;
            while (index < line.Length && (line[index] == ' ' || line[index] == '\t'))
            {
                indentColumns += line[index] == '\t' ? 4 : 1;
                index++;
            }

            if (indentColumns / 2 + 1 > MaxDepth && IsListMarker(line, index))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsListMarker(string line, int index)
    {
        if (index >= line.Length)
        {
            return false;
        }

        if ((line[index] is '-' or '+' or '*') && index + 1 < line.Length && char.IsWhiteSpace(line[index + 1]))
        {
            return true;
        }

        var digits = index;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]) && digits - index < 9)
        {
            digits++;
        }

        return digits > index && digits + 1 < line.Length &&
            line[digits] is '.' or ')' && char.IsWhiteSpace(line[digits + 1]);
    }

    private static void EnsureDepth(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new MarkdownDepthLimitException();
        }
    }

    private sealed class MarkdownDepthLimitException : Exception { }
}
