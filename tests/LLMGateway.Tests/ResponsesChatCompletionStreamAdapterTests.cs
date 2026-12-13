using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Tests;

public sealed class ResponsesChatCompletionStreamAdapterTests
{
    [Fact]
    public void Text_events_become_chat_chunks_and_done_marker()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model");

        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"type\":\"response.output_text.delta\",\"delta\":\"你好\"}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\",\"usage\":{\"input_tokens\":2,\"output_tokens\":1,\"total_tokens\":3}}}")))
            .ToArray();

        using var textChunk = JsonDocument.Parse(events[1].Data);
        using var finalChunk = JsonDocument.Parse(events[2].Data);
        Assert.Equal("你好", textChunk.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString());
        Assert.Equal("stop", finalChunk.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        Assert.Equal("[DONE]", events[^1].Data);
        Assert.Equal(3, adapter.Tokens.TotalTokens);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[DONE]")]
    [InlineData("""{"type":"response.failed","response":{"usage":{"total_tokens":4}}}""")]
    [InlineData("""{"type":"response.incomplete","response":{"usage":{"total_tokens":4}}}""")]
    [InlineData("""{"type":"response.completed","response":{"status":"failed","usage":{"total_tokens":4}}}""")]
    [InlineData("""{"type":"response.completed","response":{"error":{"code":"failed"},"usage":{"total_tokens":4}}}""")]
    [InlineData("""{"type":"response.completed","usage":{"total_tokens":4}}""")]
    [InlineData("""{"type":"response.completed","response":""")]
    public void Untrusted_end_never_reports_success_or_usage(string? terminal)
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("m", requireTrustedTerminal: true, includeUsage: true);
        adapter.Convert(new ServerSentEvent("""{"type":"response.in_progress","response":{"usage":{"total_tokens":42}}}"""));
        var items = terminal is null ? adapter.Complete().ToArray() : adapter.Convert(new ServerSentEvent(terminal)).ToArray();
        Assert.True(adapter.HasError);
        Assert.False(adapter.Tokens.HasAnyValue);
        Assert.Equal("error", Assert.Single(items, item => !item.IsDone).Event);
        Assert.True(items[^1].IsDone);
        Assert.Empty(adapter.Convert(new ServerSentEvent("""{"type":"response.completed","response":{"usage":{"total_tokens":4}}}""")));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"input_tokens":null,"output_tokens":"2","total_tokens":-1,"output_tokens_details":{"reasoning_tokens":{}}}""")]
    public void Missing_or_malformed_usage_is_not_reported_as_zero(string usage)
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("m", requireTrustedTerminal: true, includeUsage: true);
        adapter.Start();
        var frames = adapter.Convert(new ServerSentEvent("{\"type\":\"response.completed\",\"response\":{\"usage\":" + usage + "}}"));
        Assert.False(adapter.HasError);
        Assert.False(adapter.Tokens.HasAnyValue);
        Assert.Equal(2, frames.Count);
        Assert.Contains("\"finish_reason\":\"stop\"", frames[0].Data);
        Assert.True(frames[^1].IsDone);
    }

    [Fact]
    public void Tool_calls_finish_before_partial_usage_and_repeated_terminals_are_ignored()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("m", requireTrustedTerminal: true, includeUsage: true);
        adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call","name":"lookup"}}"""));
        var terminal = new ServerSentEvent("""{"type":"response.completed","response":{"usage":{"input_tokens":8,"input_tokens_details":{"cached_tokens":0}}}}""");
        var frames = adapter.Convert(terminal);
        Assert.Equal(3, frames.Count);
        Assert.Contains("\"finish_reason\":\"tool_calls\"", frames[0].Data);
        using var doc = JsonDocument.Parse(frames[1].Data);
        var usage = doc.RootElement.GetProperty("usage");
        Assert.Equal(8, usage.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(0, usage.GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
        Assert.Equal(2, usage.EnumerateObject().Count());
        Assert.True(frames[^1].IsDone);
        Assert.Empty(adapter.Convert(terminal));
        Assert.Empty(adapter.Convert(new ServerSentEvent("[DONE]")));
        Assert.Empty(adapter.Complete());
    }

    [Fact]
    public void Function_call_events_keep_a_stable_tool_index()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model");
        _ = adapter.Start().ToArray();

        var added = adapter.Convert(new ServerSentEvent("{\"type\":\"response.output_item.added\",\"item\":{\"type\":\"function_call\",\"id\":\"item_1\",\"call_id\":\"call_1\",\"name\":\"lookup\"}}"));
        var delta = adapter.Convert(new ServerSentEvent("{\"type\":\"response.function_call_arguments.delta\",\"call_id\":\"call_1\",\"delta\":\"{\\\"id\\\":1}\"}"));

        using var addedJson = JsonDocument.Parse(Assert.Single(added).Data);
        using var deltaJson = JsonDocument.Parse(Assert.Single(delta).Data);
        Assert.Equal(0, addedJson.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("index").GetInt32());
        Assert.Equal(0, deltaJson.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("index").GetInt32());
        Assert.Equal("{\"id\":1}", deltaJson.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
    }

    [Fact]
    public void Function_call_thought_signature_is_preserved_in_chat_tool_call()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("gemini-3-pro");
        _ = adapter.Start().ToArray();

        var added = adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.added","item":{"type":"function_call","id":"item_1","call_id":"call_1","name":"glob","extra_content":{"google":{"thought_signature":"AQIDBA=="}}}}"""));

        using var json = JsonDocument.Parse(Assert.Single(added).Data);
        var tool = json.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0];
        Assert.Equal("AQIDBA==", tool.GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
    }

    [Fact]
    public void Require_trusted_terminal_fails_when_completed_event_is_missing()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model", requireTrustedTerminal: true);
        _ = adapter.Start().ToArray();
        _ = adapter.Convert(new ServerSentEvent("{\"type\":\"response.output_text.delta\",\"delta\":\"partial text\"}")).ToArray();

        var finished = adapter.Complete().ToArray();
        Assert.True(adapter.HasError);
        Assert.Contains(finished, e => e.Data.Contains("The upstream Responses stream ended without a terminal completed event"));
    }

    [Fact]
    public void Require_trusted_terminal_succeeds_when_completed_event_is_present()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model", requireTrustedTerminal: true);
        _ = adapter.Start().ToArray();
        _ = adapter.Convert(new ServerSentEvent("{\"type\":\"response.output_text.delta\",\"delta\":\"full text\"}")).ToArray();
        var completed = adapter.Convert(new ServerSentEvent("{\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\"}}")).ToArray();

        Assert.False(adapter.HasError);
        Assert.Equal("[DONE]", completed[^1].Data);
        Assert.Empty(adapter.Complete().ToArray());
    }
}
