using System.Text.Json.Nodes;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class CodexThreadTitleMarkerTests
{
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
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"{\\\"title\\\":\\\"fix\\\"}\"}\n\n" +
            "event: response.content_part.done\n" +
            "data: {\"type\":\"response.content_part.done\",\"part\":{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"fix\\\"}\"}}\n\n" +
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"fix\\\"}\"}]}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"title\\\":\\\"fix\\\"}\"}]}]}}\n\n";

        Assert.True(CodexThreadTitleMarker.TryMarkStream(stream, out var marked), stream);
        Assert.Contains("G:fix", marked, StringComparison.Ordinal);
        Assert.Contains("response.output_item.done", marked, StringComparison.Ordinal);
        Assert.Contains("response.completed", marked, StringComparison.Ordinal);
        Assert.Equal(4, marked.Split("G:fix", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Does_not_rewrite_a_stream_without_the_final_item()
    {
        const string stream = """
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","delta":"{\"title\":\"fix\"}"}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"title\":\"fix\"}"}]}]}}

            """;

        Assert.False(CodexThreadTitleMarker.TryMarkStream(stream, out var marked));
        Assert.Equal(stream, marked);
    }
}
