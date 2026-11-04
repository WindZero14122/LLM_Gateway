using System.Text.Json.Nodes;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class CodexThreadTitleMarkerTests
{
    [Theory]
    [InlineData("", true)]
    [InlineData(",\"required\":[\"title\",\"description\",\"unknown\"]", false)]
    [InlineData(",\"oneOf\":[]", false)]
    public void Quota_fallback_requires_supported_schema(string extra, bool expected)
    {
        var request = "{\"text\":{\"format\":{\"type\":\"json_schema\",\"schema\":{\"type\":\"object\",\"properties\":{\"title\":{\"type\":\"string\"},\"description\":{\"type\":\"string\"}}" + extra + "}}}}";
        Assert.Equal(expected, CodexThreadTitleMarker.SupportsQuotaFallback(request));
        Assert.False(CodexThreadTitleMarker.SupportsQuotaFallback("{}"));
        Assert.False(CodexThreadTitleMarker.SupportsQuotaFallback(request.Replace("\"type\":\"string\"", "\"type\":\"string\",\"maxLength\":1")));
    }

    [Fact]
    public void Recognizes_only_the_codex_thread_title_metadata()
    {
        Assert.True(CodexThreadTitleMarker.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}"""));
        Assert.False(CodexThreadTitleMarker.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"user\"}"}}"""));
        Assert.False(CodexThreadTitleMarker.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"not-json"}}"""));
    }

    [Fact]
    public void Classifies_title_metadata_origin_without_exposing_its_value()
    {
        const string body = """{"client_metadata":{"x-codex-turn-metadata":"{\"thread_source\":\"thread_title\"}"}}""";
        const string metadata = """{"thread_source":"thread_title"}""";

        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.ClassifyThreadTitleRequest(body, null, out var bodySource));
        Assert.Equal(CodexThreadTitleMarker.MetadataSource.Body, bodySource);
        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.ClassifyThreadTitleRequest(body, metadata, out var bothSource));
        Assert.Equal(CodexThreadTitleMarker.MetadataSource.Both, bothSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Builds_codex_compatible_local_quota_fallback_that_can_be_marked(bool streaming)
    {
        var response = CodexThreadTitleMarker.CreateFallbackResponse(streaming);

        if (streaming)
        {
            Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
                CodexThreadTitleMarker.TryMarkStreamWithResult(response, out var marked));
            Assert.Contains("G:新会话", marked, StringComparison.Ordinal);
            Assert.Contains("response.completed", marked, StringComparison.Ordinal);
            Assert.EndsWith("data: [DONE]\n\n", marked, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
                CodexThreadTitleMarker.TryMarkJsonWithResult(response, out var marked));
            Assert.Contains("G:新会话", marked, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Recognizes_a_valid_title_metadata_header_and_rejects_conflicts()
    {
        const string titleMetadata = """{"request_kind":"turn","thread_source":"thread_title"}""";
        Assert.True(CodexThreadTitleMarker.IsThreadTitleRequest("""{"model":"m"}""", titleMetadata));
        Assert.True(CodexThreadTitleMarker.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}""",
            titleMetadata));
        Assert.False(CodexThreadTitleMarker.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"user\"}"}}""",
            titleMetadata));
        Assert.Equal(CodexThreadTitleMarker.MarkResult.MetadataConflict,
            CodexThreadTitleMarker.ClassifyThreadTitleRequest(
                """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"user\"}"}}""",
                titleMetadata));
    }

    [Fact]
    public void Classifies_an_ordinary_request_separately_from_a_missing_title_item()
    {
        Assert.Equal(CodexThreadTitleMarker.MarkResult.NotTitleRequest,
            CodexThreadTitleMarker.ClassifyThreadTitleRequest(
                """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"thread_source\":\"user\"}"}}""",
                requestMetadata: null));
        Assert.Equal(CodexThreadTitleMarker.MarkResult.NotTitleRequest,
            CodexThreadTitleMarker.ClassifyThreadTitleRequest(
                """{"model":"m"}""",
                requestMetadata: null));
    }

    [Fact]
    public void Marks_only_the_title_property_in_a_json_response()
    {
        const string response = """
            {"id":"resp","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"修复登录超时\"}"}]}],"usage":{"input_tokens":1,"output_tokens":1,"total_tokens":2}}
            """;

        Assert.True(CodexThreadTitleMarker.TryMarkJson(response, out var marked));
        var root = JsonNode.Parse(marked)!.AsObject();
        var text = root["output"]![0]!["content"]![0]!["text"]!.GetValue<string>();

        Assert.Equal("""{"title":"G:修复登录超时"}""", text);
        Assert.Equal(1, root["usage"]!["input_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void Does_not_change_an_unrelated_assistant_response()
    {
        const string response = """
            {"id":"resp","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ordinary answer"}]}]}
            """;

        Assert.False(CodexThreadTitleMarker.TryMarkJson(response, out var marked));
        Assert.Equal(response, marked);
    }

    [Fact]
    public void Does_not_mark_a_response_with_multiple_assistant_text_items()
    {
        const string response = """
            {"id":"resp","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"first\"}"}]},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"second\"}"}]}]}
            """;

        Assert.False(CodexThreadTitleMarker.TryMarkJson(response, out var marked));
        Assert.Equal(response, marked);
    }

    [Fact]
    public void Does_not_mark_output_text_from_a_non_assistant_message()
    {
        const string response = """
            {"id":"resp","status":"completed","output":[{"type":"message","role":"user","content":[{"type":"output_text","text":"{\\"title\\":\\"not a title response\\"}"}]}]}
            """;

        Assert.False(CodexThreadTitleMarker.TryMarkJson(response, out var marked));
        Assert.Equal(response, marked);
    }

    [Fact]
    public void Truncates_the_title_to_unicode_scalar_values_after_adding_the_prefix()
    {
        var title = new string('a', 40);
        Assert.True(CodexThreadTitleMarker.TryBuildMarkedTitle(title, out var marked));

        Assert.Equal("G:" + new string('a', 34), marked);
        Assert.Equal(36, marked.EnumerateRunes().Count());
    }

    [Fact]
    public void Does_not_split_a_supplementary_unicode_scalar_at_the_title_limit()
    {
        var title = string.Concat(Enumerable.Repeat("😀", 40));
        Assert.True(CodexThreadTitleMarker.TryBuildMarkedTitle(title, out var marked));

        Assert.Equal("G:" + string.Concat(Enumerable.Repeat("😀", 34)), marked);
        Assert.Equal(36, marked.EnumerateRunes().Count());
        Assert.Equal(70, marked.Length);
    }

    [Fact]
    public void Does_not_duplicate_an_existing_prefix()
    {
        Assert.False(CodexThreadTitleMarker.TryBuildMarkedTitle("G:already marked", out var marked));
        Assert.Equal("G:already marked", marked);
    }

    [Fact]
    public void Reflows_stream_title_delta_and_final_item_from_the_final_item_text()
    {
        var stream = "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_title\",\"delta\":\"{\\\"title\\\":\\\"fix\\\"}\"}\n\n" +
            "event: response.content_part.done\n" +
            "data: {\"type\":\"response.content_part.done\",\"item_id\":\"msg_title\",\"part\":{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"fix\\\"}\"}}\n\n" +
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"item\":{\"id\":\"msg_title\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"fix\\\"}\"}]}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp\",\"status\":\"completed\",\"output\":[{\"id\":\"msg_title\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"fix\\\"}\"}]}]}}\n\n";

        Assert.True(CodexThreadTitleMarker.TryMarkStream(stream, out var marked), stream);
        Assert.Contains("G:fix", marked, StringComparison.Ordinal);
        Assert.Contains("response.output_item.done", marked, StringComparison.Ordinal);
        Assert.Contains("response.completed", marked, StringComparison.Ordinal);
        Assert.Equal(4, marked.Split("G:fix", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Marks_a_stream_when_the_terminal_response_omits_its_output()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","delta":"{\"title\":\"fix\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Contains("G:fix", marked, StringComparison.Ordinal);
    }

    [Fact]
    public void Marks_an_empty_terminal_stream_from_the_completed_output_item_alone()
    {
        const string stream = """
            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Contains("\"text\":\"{\\\"title\\\":\\\"G:fix\\\"}\"", marked, StringComparison.Ordinal);
        Assert.Contains("\"output\":[]", marked, StringComparison.Ordinal);
    }

    [Fact]
    public void Reports_missing_item_when_the_terminal_response_omits_its_output()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","delta":"{\"title\":\"fix\"}"}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.MissingCompletedTitleItem,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Equal(stream, marked);
    }

    [Fact]
    public void Does_not_rewrite_a_stream_with_conflicting_completed_title_text()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","delta":"{\"title\":\"fix\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"other\"}"}]}]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.ConflictingTitleText,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Equal(stream, marked);
    }

    [Fact]
    public void Reports_upstream_not_completed_for_incomplete_streams()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","delta":"{\"title\":\"fix\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}}

            event: response.incomplete
            data: {"type":"response.incomplete","response":{"id":"resp","status":"incomplete","output":[]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.UpstreamNotCompleted,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Equal(stream, marked);
    }

    [Fact]
    public void Rewrites_only_target_message_events_when_other_text_exists()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_other","output_index":0,"delta":"other"}

            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","output_index":1,"delta":"{\"title\":\"fix\"}"}

            event: response.output_text.done
            data: {"type":"response.output_text.done","item_id":"msg_other","output_index":0,"text":"other"}

            event: response.output_text.done
            data: {"type":"response.output_text.done","item_id":"msg_title","output_index":1,"text":"{\"title\":\"fix\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","output_index":1,"item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Contains("data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_other\",\"output_index\":0,\"delta\":\"other\"}", marked, StringComparison.Ordinal);
        Assert.Contains("\"text\":\"other\"", marked, StringComparison.Ordinal);
        Assert.Equal(4, marked.Split("G:fix", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Ignores_an_invalid_delta_identity_but_still_marks_the_completed_title_item()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":1,"delta":"{\"title\":\"fix\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Contains(
            "data: {\"type\":\"response.output_text.delta\",\"item_id\":1,\"delta\":\"{\\\"title\\\":\\\"fix\\\"}\"}",
            marked,
            StringComparison.Ordinal);
        Assert.Contains("\"text\":\"{\\\"title\\\":\\\"G:fix\\\"}\"", marked, StringComparison.Ordinal);
    }

    [Fact]
    public void Reports_already_marked_title_without_rewriting()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","delta":"{\"title\":\"G:fix\"}"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"G:fix\"}"}]}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.AlreadyMarked,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Equal(stream, marked);
    }

    [Fact]
    public void Preserves_sse_ids_retry_comments_done_and_crlf_while_reflowing_title_deltas()
    {
        var stream =
            "id: 1\r\n" +
            "event: response.output_text.delta\r\n" +
            ": keep-alive\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_title\",\"delta\":\"{\\\"title\\\":\\\"fi\\\"}\"}\r\n" +
            "\r\n" +
            "retry: 1200\r\n" +
            "event: response.output_text.delta\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_title\",\"delta\":\"{\\\"title\\\":\\\"x\\\"}\"}\r\n" +
            "\r\n" +
            "event: response.output_item.done\r\n" +
            "data: {\"type\":\"response.output_item.done\",\"item\":{\"id\":\"msg_title\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"fix\\\"}\"}]}}\r\n" +
            "\r\n" +
            "event: response.completed\r\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp\",\"status\":\"completed\",\"output\":[]}}\r\n" +
            "\r\n" +
            "data: [DONE]\r\n" +
            "\r\n";

        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Contains("id: 1\r\n", marked, StringComparison.Ordinal);
        Assert.Contains("retry: 1200\r\n", marked, StringComparison.Ordinal);
        Assert.Contains(": keep-alive\r\n", marked, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]\r\n\r\n", marked, StringComparison.Ordinal);
        Assert.Contains("\"delta\":\"{\\\"title\\\":\\\"G:fix\\\"}\"", marked, StringComparison.Ordinal);
        Assert.Contains("\"delta\":\"\"", marked, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", marked.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void Rewrites_the_completed_title_content_and_preserves_another_text_part()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","output_index":2,"content_index":0,"delta":"{\"title\":\"fix\"}"}

            event: response.output_text.delta
            data: {"type":"response.output_text.delta","item_id":"msg_title","output_index":2,"content_index":1,"delta":"other"}

            event: response.content_part.done
            data: {"type":"response.content_part.done","item_id":"msg_title","output_index":2,"content_index":0,"part":{"type":"output_text","text":"{\"title\":\"fix\"}"}}

            event: response.content_part.done
            data: {"type":"response.content_part.done","item_id":"msg_title","output_index":2,"content_index":1,"part":{"type":"output_text","text":"other"}}

            event: response.output_item.done
            data: {"type":"response.output_item.done","output_index":2,"item":{"id":"msg_title","type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"},{"type":"input_image","image_url":"data:image/png;base64,AA=="}]}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[]}}

            """;

        Assert.Equal(CodexThreadTitleMarker.MarkResult.Marked,
            CodexThreadTitleMarker.TryMarkStreamWithResult(stream, out var marked));
        Assert.Contains(
            "\"content_index\":1,\"delta\":\"other\"",
            marked,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"content_index\":1,\"part\":{\"type\":\"output_text\",\"text\":\"other\"}",
            marked,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"content_index\":0,\"part\":{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"G:fix\\\"}\"}",
            marked,
            StringComparison.Ordinal);
    }
}
