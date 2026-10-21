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
