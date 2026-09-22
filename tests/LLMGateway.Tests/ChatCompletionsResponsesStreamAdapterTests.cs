using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Tests;

public sealed class ChatCompletionsResponsesStreamAdapterTests
{
    [Fact]
    public void Chat_text_chunks_become_responses_delta_and_completed_events()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"id\":\"chatcmpl_1\",\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"hello\"},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}")))
            .ToArray();

        Assert.Contains(events, item => item.Event == "response.output_text.delta");
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        Assert.Equal("completed", json.RootElement.GetProperty("response").GetProperty("status").GetString());
        Assert.Contains("hello", completed.Data, StringComparison.Ordinal);
    }

    [Fact]
    public void Chat_function_chunks_become_responses_function_events()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        _ = adapter.Start();
        var added = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"lookup\"}}]},\"finish_reason\":null}]}"));
        var delta = adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"id\\\":1}\"}}]},\"finish_reason\":null}]}"));

        Assert.Contains(added, item => item.Event == "response.output_item.added");
        Assert.Contains(delta, item => item.Event == "response.function_call_arguments.delta");
    }
}
