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
    public void Replayed_added_and_delta_events_are_ignored_without_breaking_incremental_arguments()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model");
        _ = adapter.Start().ToArray();

        var added = new ServerSentEvent("""{"type":"response.output_item.added","output_index":0,"sequence_number":1,"item":{"type":"function_call","id":"item_1","call_id":"call_1","name":"lookup","arguments":"["}}""");
        var firstDelta = new ServerSentEvent("""{"type":"response.function_call_arguments.delta","output_index":0,"item_id":"item_1","sequence_number":2,"delta":"1"}""");
        var repeatedDeltaWithNewSequence = new ServerSentEvent("""{"type":"response.function_call_arguments.delta","output_index":0,"item_id":"item_1","sequence_number":3,"delta":"1"}""");
        var secondDelta = new ServerSentEvent("""{"type":"response.function_call_arguments.delta","output_index":0,"item_id":"item_1","sequence_number":4,"delta":"]"}""");

        var addedResult = adapter.Convert(added).ToArray();
        Assert.Contains(addedResult, static item => item.Data.Contains("\"arguments\":\"[\"", StringComparison.Ordinal));
        Assert.Single(adapter.Convert(firstDelta));
        Assert.Empty(adapter.Convert(firstDelta));
        Assert.Single(adapter.Convert(repeatedDeltaWithNewSequence));
        Assert.Single(adapter.Convert(secondDelta));
        Assert.Empty(adapter.Convert(added));

        var argumentChunks = adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.done","output_index":0,"item":{"type":"function_call","id":"item_1","call_id":"call_1","name":"lookup","arguments":"[11]"}}""")).ToArray();
        Assert.Empty(argumentChunks);
    }

    [Fact]
    public void Duplicate_delta_payload_without_event_id_is_ignored_but_parallel_tools_keep_separate_indexes()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model");
        _ = adapter.Start().ToArray();

        var firstTool = adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.added","output_index":0,"item":{"type":"function_call","id":"item_1","call_id":"call_1","name":"first"}}"""));
        var secondTool = adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.added","output_index":1,"item":{"type":"function_call","id":"item_2","call_id":"call_2","name":"second"}}"""));
        var firstDelta = new ServerSentEvent("""{"type":"response.function_call_arguments.delta","output_index":0,"item_id":"item_1","delta":"A"}""");
        var secondDelta = new ServerSentEvent("""{"type":"response.function_call_arguments.delta","output_index":1,"item_id":"item_2","delta":"A"}""");

        Assert.Single(firstTool);
        Assert.Single(secondTool);
        Assert.Single(adapter.Convert(firstDelta));
        Assert.Empty(adapter.Convert(firstDelta));
        var secondResult = Assert.Single(adapter.Convert(secondDelta));

        using var secondJson = JsonDocument.Parse(secondResult.Data);
        var secondCall = secondJson.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0];
        Assert.Equal(1, secondCall.GetProperty("index").GetInt32());
        Assert.Equal("A", secondCall.GetProperty("function").GetProperty("arguments").GetString());
    }
}
