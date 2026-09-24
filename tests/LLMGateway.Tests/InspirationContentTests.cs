using LLMGateway.Core.Inspirations;

namespace LLMGateway.Tests;

public sealed class InspirationContentTests
{
    [Fact]
    public void Parse_uses_first_line_as_title_and_preserves_remaining_body_lines()
    {
        var parsed = InspirationContent.Parse("  标题  \r\n正文第一行\r\n正文第二行  ");

        Assert.Equal("标题", parsed.Title);
        Assert.Equal("正文第一行\n正文第二行", parsed.Body);
    }

    [Theory]
    [InlineData("单行灵感")]
    [InlineData("标题\n")]
    [InlineData("\n正文")]
    public void Parse_keeps_single_part_content_as_a_body(string content)
    {
        var parsed = InspirationContent.Parse(content);

        Assert.Null(parsed.Title);
        Assert.Equal(content.Trim(), parsed.Body);
    }

    [Fact]
    public void Compose_round_trips_title_and_body()
    {
        Assert.Equal("标题\n正文", InspirationContent.Compose(" 标题 ", "正文"));
        Assert.Equal("正文", InspirationContent.Compose(null, "正文"));
    }

    [Fact]
    public void Clipboard_html_keeps_text_and_all_images_in_one_rich_text_payload()
    {
        var imageBytes = new byte[] { 0, 1, 2, 255 };
        var html = InspirationClipboardHtml.CreateDocument(
            "标题\n正文 <&>",
            [
                new InspirationClipboardImage("screen & one.png", "image/png", imageBytes),
                new InspirationClipboardImage("second.png", "image/png", new byte[] { 3, 4, 5 })
            ]);

        Assert.Contains("标题<br>正文 &lt;&amp;&gt;", html);
        Assert.Contains("alt=\"screen &amp; one.png\" src=\"data:image/png;base64,AAEC/w==\"", html);
        Assert.Contains("alt=\"second.png\" src=\"data:image/png;base64,AwQF\"", html);
        Assert.Equal(2, html.Split("<img ", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Clipboard_rtf_keeps_unicode_text_and_all_images_in_one_rich_text_payload()
    {
        var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82,
            0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 0 };
        var rtf = InspirationClipboardRtf.CreateDocument(
            "标题 {A}\\B\n正文",
            [
                new InspirationClipboardImage("first.png", "image/png", png),
                new InspirationClipboardImage("second.png", "image/png", new byte[] { 1, 2, 255 })
            ]);

        Assert.Contains(@"\u26631?\u-26472? \{A\}\\B\par \u27491?\u25991?", rtf);
        Assert.Contains(@"\pngblip\picw2\pich3 89504E470D0A1A0A0000000D49484452000000020000000300000000", rtf);
        Assert.Contains(@"\pngblip 0102FF", rtf);
        Assert.Equal(2, rtf.Split(@"\pict", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Automatic_review_resume_only_selects_explicitly_requested_new_items()
    {
        var existingUnreviewed = CreateItem("old-unreviewed", InspirationReviewState.None);
        var newlyQueued = CreateItem("new-requested", InspirationReviewState.Queued);
        var failed = CreateItem("failed", InspirationReviewState.Failed);
        var archived = CreateItem("archived", InspirationReviewState.Queued, DateTime.UtcNow);

        var selected = InspirationAutoReviewPolicy.SelectRequestedItems(
            [existingUnreviewed, newlyQueued, failed, archived],
            new HashSet<string>(["new-requested", "failed", "archived"], StringComparer.Ordinal));

        Assert.Equal(new[] { "new-requested" }, selected.Select(static item => item.Id));
    }

    private static InspirationItem CreateItem(string id, InspirationReviewState state, DateTime? archivedAt = null)
        => new(
            id,
            InspirationWorkspace.Local,
            "标题",
            "正文",
            null,
            false,
            "user",
            DateTime.UtcNow,
            DateTime.UtcNow,
            archivedAt,
            new InspirationReview(state, null, null, null, null, null),
            []);

    [Theory]
    [InlineData("标题\n正文", "标题\r\n正文")]
    [InlineData("正文", "正文\r\n")]
    public void IsEquivalent_ignores_textbox_line_ending_normalization(string original, string editorText)
    {
        Assert.True(InspirationContent.IsEquivalent(original, editorText));
    }

    [Fact]
    public void IsEquivalent_detects_actual_content_changes()
    {
        Assert.False(InspirationContent.IsEquivalent("标题\n原文", "标题\r\n修改"));
    }
}
