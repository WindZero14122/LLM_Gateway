using LLMGateway.App.Markdown;

namespace LLMGateway.Tests;

public sealed class ReviewMarkdownDocumentTests
{
    [Fact]
    public void ParsesReviewLikeChineseSectionsFormattingCodeAndOrderedList()
    {
        const string source = """
            【可行性】
            方案 **可行**，需要 *验证* 与 `dotnet test`，删除 ~~这段文字~~。

            【实施注意】
            1. 先准备
            2. 再执行

            【优化提示词】
            ```text
            <script>alert(1)</script>
            第二行
            ```
            """;

        var document = ReviewMarkdownDocument.Parse(source);

        Assert.Equal(source, document.Source);
        Assert.Contains(document.Paragraphs, paragraph =>
            paragraph.Kind == ReviewMarkdownParagraphKind.Heading && paragraph.HeadingLevel == 3 &&
            Text(paragraph) == "【可行性】");
        Assert.Contains(document.Paragraphs.SelectMany(paragraph => paragraph.Spans), span => span.Text == "可行" && span.Bold);
        Assert.Contains(document.Paragraphs.SelectMany(paragraph => paragraph.Spans), span => span.Text == "验证" && span.Italic);
        Assert.Contains(document.Paragraphs.SelectMany(paragraph => paragraph.Spans), span =>
            span.Text == "这段文字" && span.Strikethrough && !span.Bold && !span.Italic);
        Assert.Contains(document.Paragraphs.SelectMany(paragraph => paragraph.Spans), span => span.Text == "dotnet test" && span.Code);
        Assert.Contains(document.Paragraphs, paragraph => paragraph.Marker == "1." && Text(paragraph) == "先准备");
        Assert.Contains(document.Paragraphs, paragraph => paragraph.Marker == "2." && Text(paragraph) == "再执行");
        var code = Assert.Single(document.Paragraphs, paragraph => paragraph.Kind == ReviewMarkdownParagraphKind.Code);
        Assert.Contains("<script>alert(1)</script>", Text(code));
        Assert.Contains("第二行", Text(code));
        Assert.All(code.Spans, span => Assert.False(span.Code));
    }

    [Fact]
    public void KeepsPlainTextAndMalformedMarkdownVisibleWithoutChangingSource()
    {
        const string unsupportedExtras = "++insert++ ==mark== ~sub~ ^super^";
        var literalExtras = ReviewMarkdownDocument.Parse(unsupportedExtras);
        Assert.Equal(unsupportedExtras, string.Concat(literalExtras.Paragraphs.Select(Text)));
        Assert.All(literalExtras.Paragraphs.SelectMany(paragraph => paragraph.Spans),
            span => Assert.False(span.Bold || span.Italic || span.Strikethrough));

        const string plain = "普通文本 **未闭合 <b>标签";
        var plainDocument = ReviewMarkdownDocument.Parse(plain);
        Assert.Equal(plain, plainDocument.Source);
        Assert.Contains(plain, string.Concat(plainDocument.Paragraphs.Select(Text)));

        const string malformed = "**未闭合强调\n[可见标签](javascript:alert(1)";
        var malformedDocument = ReviewMarkdownDocument.Parse(malformed);
        Assert.Equal(malformed, malformedDocument.Source);
        Assert.Contains("未闭合强调", string.Concat(malformedDocument.Paragraphs.Select(Text)));
        Assert.Contains("可见标签", string.Concat(malformedDocument.Paragraphs.Select(Text)));
    }

    [Fact]
    public void PreservesNestedListsAndOrderedStart()
    {
        const string source = """
            7. outer
                - inner
            8. next
            """;

        var paragraphs = ReviewMarkdownDocument.Parse(source).Paragraphs;

        Assert.Contains(paragraphs, paragraph => paragraph.Marker == "7." && Text(paragraph) == "outer");
        Assert.Contains(paragraphs, paragraph => paragraph.Marker == "-" && paragraph.Indent > 1 && Text(paragraph) == "inner");
        Assert.Contains(paragraphs, paragraph => paragraph.Marker == "8." && Text(paragraph) == "next");
    }

    [Fact]
    public void OnlySafeAbsoluteHttpLinksAreExposedAndImagesBecomeAltText()
    {
        const string source = """
            [https](https://example.com/path) [http](http://example.com) [relative](../file) [file](file:///tmp/a) [script](javascript:alert(1)) [data](data:text/plain,x) [credentials](https://user:pass@example.com)

            ![image alt](https://example.com/image.png)
            """;

        var paragraphs = ReviewMarkdownDocument.Parse(source).Paragraphs;
        var links = paragraphs.SelectMany(paragraph => paragraph.Spans).ToList();

        Assert.Equal("https", Assert.Single(links, span => span.Text == "https").Text);
        Assert.Equal("https", Assert.Single(links, span => span.Text == "https").Link!.Scheme);
        Assert.Equal("http", Assert.Single(links, span => span.Text == "http").Link!.Scheme);
        Assert.All(links.Where(span => new[] { "relative", "file", "script", "data", "credentials" }.Contains(span.Text)),
            span => Assert.Null(span.Link));
        var imageAlt = Assert.Single(links, span => span.Text == "image alt");
        Assert.Null(imageAlt.Link);
        Assert.DoesNotContain(links, span => span.Text.Contains("image.png", StringComparison.Ordinal));
    }

    [Fact]
    public void CommonMarkAutolinksPreserveVisibleTargetsAndOnlyHttpAutolinksAreClickable()
    {
        const string source = "<https://example.com> <reader@example.com> [control](https://example.com/a\u0001b) &amp;";

        var spans = ReviewMarkdownDocument.Parse(source).Paragraphs.SelectMany(paragraph => paragraph.Spans).ToList();
        var web = Assert.Single(spans, span => span.Text == "https://example.com");
        var email = Assert.Single(spans, span => span.Text == "reader@example.com");

        Assert.Equal(Uri.UriSchemeHttps, web.Link!.Scheme);
        Assert.Null(email.Link);
        Assert.Contains("[control](https://example.com/a\u0001b)", string.Concat(spans.Select(span => span.Text)));
        Assert.All(spans.Where(span => span.Link is not null), span => Assert.Equal("https", span.Link!.Scheme));
        Assert.Contains(spans, span => span.Text == "&");
        Assert.DoesNotContain(spans, span => span.Text.Contains("HtmlEntityInline", StringComparison.Ordinal));
    }

    [Fact]
    public void HtmlScriptAndImageSyntaxNeverCreateActiveContent()
    {
        const string source = """
            <script>run()</script>

            <img src="https://example.com/pixel" onerror="run()">

            ![safe label](https://example.com/image)
            """;

        var document = ReviewMarkdownDocument.Parse(source);
        var allText = string.Concat(document.Paragraphs.Select(Text));

        Assert.Equal(source, document.Source);
        Assert.Contains("<script>run()</script>", allText);
        Assert.Contains("<img src=", allText);
        Assert.Contains("safe label", allText);
        Assert.DoesNotContain("https://example.com/image", allText);
        Assert.DoesNotContain(document.Paragraphs.SelectMany(paragraph => paragraph.Spans), span => span.Link is not null);
    }

    [Fact]
    public void CodeFenceContentIsKeptLiteralAndLineBreaksArePreserved()
    {
        const string source = "```html\n<b>one</b>\n<script>two()</script>\n```";

        var code = Assert.Single(ReviewMarkdownDocument.Parse(source).Paragraphs);

        Assert.Equal(ReviewMarkdownParagraphKind.Code, code.Kind);
        Assert.Contains("<b>one</b>\n<script>two()</script>", Text(code));
        Assert.All(code.Spans, span => Assert.False(span.Code));
        Assert.DoesNotContain(code.Spans, span => span.Link is not null);
    }

    [Fact]
    public void ParsesQuotesThematicBreakAndSoftOrHardBreaksAsVisibleText()
    {
        const string source = "first soft\nbreak  \nhard\n\n> quoted\n> \n> ### quote heading\n> \n> ```text\n> quote code\n> ```\n\n---";

        var paragraphs = ReviewMarkdownDocument.Parse(source).Paragraphs;

        Assert.Contains(paragraphs, paragraph => Text(paragraph) == "first soft\nbreak\nhard");
        Assert.Contains(paragraphs, paragraph => paragraph.Kind == ReviewMarkdownParagraphKind.Quote && Text(paragraph) == "quoted");
        Assert.Contains(paragraphs, paragraph => paragraph.Kind == ReviewMarkdownParagraphKind.Heading &&
            paragraph.HeadingLevel == 3 && Text(paragraph) == "quote heading" && paragraph.Indent > 0);
        var quoteCode = Assert.Single(paragraphs, paragraph => paragraph.Kind == ReviewMarkdownParagraphKind.Code);
        Assert.Contains("quote code", Text(quoteCode));
        Assert.True(quoteCode.Indent > 0);
        Assert.All(quoteCode.Spans, span => Assert.False(span.Code));
        Assert.Contains(paragraphs, paragraph => paragraph.Kind == ReviewMarkdownParagraphKind.Separator);
    }

    [Fact]
    public void OverLimitAndOverDepthInputsFallBackToCompletePlainText()
    {
        var tooLarge = new string('x', 65_537);
        var largeDocument = ReviewMarkdownDocument.Parse(tooLarge);
        Assert.Equal(tooLarge, largeDocument.Source);
        Assert.Equal(tooLarge, Text(Assert.Single(largeDocument.Paragraphs)));

        var tooDeep = string.Join("\n", Enumerable.Range(0, 40)
            .Select(level => new string(' ', level * 2) + "- item")) + "\n";
        var deepDocument = ReviewMarkdownDocument.Parse(tooDeep);
        Assert.Equal(tooDeep, deepDocument.Source);
        Assert.Equal(tooDeep, Text(Assert.Single(deepDocument.Paragraphs)));

        var deepQuote = string.Concat(Enumerable.Repeat("> ", 40)) + "quoted";
        var quoteDocument = ReviewMarkdownDocument.Parse(deepQuote);
        Assert.Equal(deepQuote, quoteDocument.Source);
        Assert.Equal(deepQuote, Text(Assert.Single(quoteDocument.Paragraphs)));
    }

    [Fact]
    public void NullInputProducesEmptyDocument()
    {
        var document = ReviewMarkdownDocument.Parse(null);

        Assert.Equal(string.Empty, document.Source);
        Assert.Empty(document.Paragraphs);
    }

    [Fact]
    public void SeparateParsesKeepMarkdownAndUnsafeLinksScopedToOneSource()
    {
        var first = ReviewMarkdownDocument.Parse("**first** [safe](https://example.com/path)");
        var second = ReviewMarkdownDocument.Parse("second *literal* [unsafe](javascript:alert(1))");

        var firstSpans = first.Paragraphs.SelectMany(paragraph => paragraph.Spans).ToList();
        var secondSpans = second.Paragraphs.SelectMany(paragraph => paragraph.Spans).ToList();

        Assert.Contains(firstSpans, span => span.Text == "first" && span.Bold);
        Assert.Contains(firstSpans, span => span.Text == "safe" && span.Link is { Scheme: "https" });
        Assert.Contains(secondSpans, span => span.Text == "literal" && span.Italic);
        Assert.Contains(secondSpans, span => span.Text == "unsafe" && span.Link is null);
        Assert.DoesNotContain(secondSpans, span => span.Link is not null);
    }

    private static string Text(ReviewMarkdownParagraph paragraph) =>
        string.Concat(paragraph.Spans.Select(span => span.Text));

}
