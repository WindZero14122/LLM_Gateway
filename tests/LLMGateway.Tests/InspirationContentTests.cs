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
