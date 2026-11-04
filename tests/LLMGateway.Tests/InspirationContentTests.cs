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

    [Theory]
    [InlineData("{\"review\":\"建议先做小范围验证。\",\"priority\":\"P2\"}", "建议先做小范围验证。", "P2")]
    [InlineData("{\"review\":\"保持当前优先级。\",\"priority\":null,\"suggested_priority\":\"P0\"}", "保持当前优先级。", null)]
    [InlineData("{\"review\":\"兼容旧评审字段。\",\"suggested_priority\":\"P1\"}", "兼容旧评审字段。", "P1")]
    public void Review_answer_parser_reads_direct_priority_and_preserves_explicit_null(
        string answer,
        string expectedText,
        string? expectedPriority)
    {
        var parsed = InspirationReviewAnswerParser.Parse(answer);

        Assert.Equal(expectedText, parsed.Text);
        Assert.Equal(expectedPriority is null ? null : Enum.Parse<InspirationPriority>(expectedPriority), parsed.Priority);
    }

    [Fact]
    public void Review_answer_parser_accepts_fenced_json_and_ignores_invalid_priority()
    {
        var parsed = InspirationReviewAnswerParser.Parse("```json\n{\"review\":\"评审内容\",\"priority\":\"P9\"}\n```");

        Assert.Equal("评审内容", parsed.Text);
        Assert.Null(parsed.Priority);
    }

    [Fact]
    public void Strict_review_parser_accepts_required_priority_and_markdown_with_fenced_html_example()
    {
        const string answer = """{"review":"## 可行性\n可行。\n## 实施注意\n先验证。\n## 优化提示词\n```html\n<div>示例</div>\n```\n```markdown\n## 可行性\n示例标题不得参与结构校验。\n```","priority":"P2"}""";

        var parsed = InspirationReviewAnswerParser.ParseStrict(answer);

        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal(InspirationPriority.P2, parsed.Answer.Priority);
        Assert.Contains("## 可行性", parsed.Answer.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{\"other\":\"缺少review字段\"}")]
    [InlineData("{\"review\":\"\"}")]
    [InlineData("{\"review\":\"   \"}")]
    public void Strict_review_parser_rejects_empty_or_missing_review(string answer)
    {
        var parsed = InspirationReviewAnswerParser.ParseStrict(answer);

        Assert.False(parsed.IsValid);
        Assert.NotNull(parsed.Error);
        Assert.Null(parsed.Answer.Priority);
    }

    [Theory]
    [InlineData("`json\n{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\nc\",\"priority\":\"P2\"}\n`", "P2")]
    [InlineData("{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\nc\"}", null)]
    [InlineData("{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\nc\",\"priority\":null}", null)]
    [InlineData("{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\nc\",\"priority\":\"0\"}", null)]
    [InlineData("{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\nc\",\"priority\":\" P0 \"}", "P0")]
    [InlineData("{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\nc\",\"priority\":\"P9\"}", null)]
    [InlineData("{\"review\":\"可行性：a；实施注意：b；优化提示词：c\",\"priority\":\"P2\"}", "P2")]
    [InlineData("{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\n<div>c</div>\",\"priority\":\"P2\"}", "P2")]
    [InlineData("{\"review\":\"## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\n[b]c[/b]\",\"priority\":\"P2\"}", "P2")]
    [InlineData("{\"review\":\"`markdown\\n## 可行性\\na\\n## 实施注意\\nb\\n## 优化提示词\\nc\\n`\",\"priority\":\"P2\"}", "P2")]
    public void Permissive_review_parser_accepts_fences_flexible_priority_and_markup(string answer, string? expectedPriority)
    {
        var parsed = InspirationReviewAnswerParser.ParseStrict(answer);

        Assert.True(parsed.IsValid, parsed.Error);
        Assert.False(string.IsNullOrWhiteSpace(parsed.Answer.Text));
        Assert.Equal(expectedPriority is null ? null : Enum.Parse<InspirationPriority>(expectedPriority), parsed.Answer.Priority);
    }

    [Fact]
    public void Strict_review_parser_does_not_reject_less_than_comparisons_or_angle_placeholders()
    {
        const string answer = """{"review":"## 可行性\na < b 且保留 <项目名> 占位符。\n## 实施注意\nb\n## 优化提示词\nc","priority":"P3"}""";

        var parsed = InspirationReviewAnswerParser.ParseStrict(answer);

        Assert.True(parsed.IsValid, parsed.Error);
    }

    [Fact]
    public void Strict_review_parser_allows_html_and_xml_examples_in_markdown_inline_code()
    {
        const string answer = """{"review":"## 可行性\n可行，`<div>内容</div>` 是 HTML 示例，`<idea>内容</idea>` 是 XML 示例。\n## 实施注意\n先验证。\n## 优化提示词\n请按需求实现。","priority":"P2"}""";

        var parsed = InspirationReviewAnswerParser.ParseStrict(answer);

        Assert.True(parsed.IsValid, parsed.Error);
    }

    [Theory]
    [InlineData("{\"priority\":\"P0\"}", InspirationPriority.P0)]
    [InlineData("{\"priority\":\"P1\"}", InspirationPriority.P1)]
    [InlineData("{\"priority\":\"P2\"}", InspirationPriority.P2)]
    [InlineData("{\"priority\":\"P3\"}", InspirationPriority.P3)]
    public void Strict_priority_parser_accepts_only_the_four_priority_values(string answer, InspirationPriority expected)
    {
        var parsed = InspirationReviewAnswerParser.ParsePriorityStrict(answer);

        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal(expected, parsed.Priority);
    }

    [Theory]
    [InlineData("")]
    [InlineData("P1")]
    [InlineData("```json\n{\"priority\":\"P1\"}\n```")]
    [InlineData("{\"priority\":\"p1\"}")]
    [InlineData("{\"priority\":\"P4\"}")]
    [InlineData("{\"priority\":\"P1\",\"review\":\"extra field\"}")]
    [InlineData("{\"suggested_priority\":\"P1\"}")]
    public void Strict_priority_parser_rejects_noncanonical_or_extra_output(string answer)
    {
        var parsed = InspirationReviewAnswerParser.ParsePriorityStrict(answer);

        Assert.False(parsed.IsValid);
        Assert.Null(parsed.Priority);
        Assert.NotNull(parsed.Error);
    }

    [Theory]
    [InlineData("{\"priority\":\"P0\"}", InspirationPriority.P0)]
    [InlineData("{\"priority\":\"P1\",\"reason\":\"核心功能\"}", InspirationPriority.P1)]
    [InlineData("`json\n{\"priority\":\"P2\",\"reason\":\"常规需求\"}\n`", InspirationPriority.P2)]
    [InlineData("{\"suggested_priority\":\"P3\"}", InspirationPriority.P3)]
    [InlineData("根据评审分析，当前需求的优先级裁决如下：{\"priority\":\"P1\"}，请按计划实施。", InspirationPriority.P1)]
    [InlineData("P0 属于阻断性问题", InspirationPriority.P0)]
    public void Llm_priority_parser_robustly_extracts_priority(string answer, InspirationPriority expected)
    {
        var parsed = InspirationReviewAnswerParser.ParsePriorityLlm(answer);

        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal(expected, parsed.Priority);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("无法给出优先级判定，缺少必要信息")]
    [InlineData("{\"priority\":\"P5\"}")]
    public void Llm_priority_parser_rejects_invalid_priority_outputs(string answer)
    {
        var parsed = InspirationReviewAnswerParser.ParsePriorityLlm(answer);

        Assert.False(parsed.IsValid);
        Assert.Null(parsed.Priority);
        Assert.NotNull(parsed.Error);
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
        Assert.Contains("data-image-src=\"data:image/png;base64,AAEC/w==\"", html);
        Assert.Contains("data-image-src=\"data:image/png;base64,AwQF\"", html);
        Assert.DoesNotContain("screen &amp; one.png", html);
        Assert.DoesNotContain("second.png", html);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, html.Split("data-image-src=", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Clipboard_html_omits_generated_attachment_name_from_text_payload()
    {
        var html = InspirationClipboardHtml.CreateDocument(
            "标题\n正文",
            [new InspirationClipboardImage("灵感图片.png", "image/png", new byte[] { 1, 2, 3 })]);

        Assert.DoesNotContain("灵感图片.png", html);
        Assert.DoesNotContain(">image<", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-image-src=\"data:image/png;base64,AQID\"", html);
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

    [Fact]
    public void Card_sort_places_reviewing_items_before_higher_priorities()
    {
        var p0 = CreateItem("p0", InspirationReviewState.None, priority: InspirationPriority.P0);
        var reviewingP3 = CreateItem("reviewing-p3", InspirationReviewState.None,
            priority: InspirationPriority.P3, isReviewing: true);
        var reviewingP1 = CreateItem("reviewing-p1", InspirationReviewState.None,
            priority: InspirationPriority.P1, isReviewing: true);

        var sorted = InspirationCardSortPolicy.Sort([p0, reviewingP3, reviewingP1]);

        Assert.Equal(new[] { "reviewing-p1", "reviewing-p3", "p0" }, sorted.Select(static item => item.Id));
    }

    [Fact]
    public void Card_sort_orders_each_priority_by_newest_then_unprioritized_last()
    {
        var now = new DateTime(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc);
        var p0 = CreateItem("p0", InspirationReviewState.None, priority: InspirationPriority.P0, createdAt: now);
        var p1Old = CreateItem("p1-old", InspirationReviewState.None, priority: InspirationPriority.P1,
            createdAt: now.AddHours(-2));
        var p1New = CreateItem("p1-new", InspirationReviewState.None, priority: InspirationPriority.P1,
            createdAt: now.AddHours(-1));
        var p2 = CreateItem("p2", InspirationReviewState.None, priority: InspirationPriority.P2, createdAt: now);
        var p3 = CreateItem("p3", InspirationReviewState.None, priority: InspirationPriority.P3, createdAt: now);
        var noPriority = CreateItem("no-priority", InspirationReviewState.None, createdAt: now.AddDays(1));

        var sorted = InspirationCardSortPolicy.Sort([noPriority, p3, p1Old, p2, p1New, p0]);

        Assert.Equal(new[] { "p0", "p1-new", "p1-old", "p2", "p3", "no-priority" },
            sorted.Select(static item => item.Id));
    }

    [Fact]
    public void Card_sort_uses_ordinal_id_as_a_stable_tie_breaker_for_equal_timestamps()
    {
        var timestamp = new DateTime(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc);
        var lowerOrdinal = CreateItem("A", InspirationReviewState.None, priority: InspirationPriority.P1,
            createdAt: timestamp);
        var higherOrdinal = CreateItem("a", InspirationReviewState.None, priority: InspirationPriority.P1,
            createdAt: timestamp);

        var sorted = InspirationCardSortPolicy.Sort([higherOrdinal, lowerOrdinal]);

        Assert.Equal(new[] { "A", "a" }, sorted.Select(static item => item.Id));
    }

    [Fact]
    public void Card_sort_archived_orders_by_newest_archived_timestamp()
    {
        var now = new DateTime(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc);
        var itemOld = CreateItem("item-old", InspirationReviewState.None, archivedAt: now.AddHours(-3), createdAt: now.AddDays(-1));
        var itemMid = CreateItem("item-mid", InspirationReviewState.None, archivedAt: now.AddHours(-1), createdAt: now.AddDays(-2));
        var itemNew = CreateItem("item-new", InspirationReviewState.None, archivedAt: now, createdAt: now.AddDays(-3));
        var itemFallback = CreateItem("item-fallback", InspirationReviewState.None, archivedAt: null, createdAt: now.AddHours(-2));

        var sorted = InspirationCardSortPolicy.SortArchived([itemOld, itemNew, itemFallback, itemMid]);

        Assert.Equal(new[] { "item-new", "item-mid", "item-fallback", "item-old" },
            sorted.Select(static item => item.Id));
    }

    private static InspirationItem CreateItem(
        string id,
        InspirationReviewState state,
        DateTime? archivedAt = null,
        InspirationPriority? priority = null,
        bool isReviewing = false,
        DateTime? createdAt = null)
        => new(
            id,
            InspirationWorkspace.Local,
            "标题",
            "正文",
            priority,
            isReviewing,
            "user",
            createdAt ?? DateTime.UtcNow,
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
