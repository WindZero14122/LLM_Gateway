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

    [Fact]
    public void A_tool_call_turn_carries_no_empty_assistant_message()
    {
        // DeepSeek and SiliconFlow open their stream with `content: null`, which
        // used to register an empty message item ahead of the function call; the
        // first-party platform never returns that shape.
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":null},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"exec_command\",\"arguments\":\"{\\\"cmd\\\":\\\"echo hi\\\"}\"}}]},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}")))
            .ToArray();

        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var output = json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray().ToArray();

        var call = Assert.Single(output);
        Assert.Equal("function_call", call.GetProperty("type").GetString());
        Assert.Equal("exec_command", call.GetProperty("name").GetString());
        Assert.DoesNotContain(events, item => item.Event == "response.output_text.delta");
    }

    [Fact]
    public void Text_before_a_tool_call_still_registers_one_message_item()
    {
        var adapter = new ChatCompletionsResponsesStreamAdapter("public-model");
        var events = adapter.Start()
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"content\":\"thinking out loud\"},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"exec_command\"}}]},\"finish_reason\":null}]}")))
            .Concat(adapter.Convert(new ServerSentEvent("{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}")))
            .ToArray();

        Assert.Equal(1, events.Count(item => item.Event == "response.output_item.added" && item.Data.Contains("\"message\"", StringComparison.Ordinal)));
        var completed = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(completed.Data);
        var kinds = json.RootElement.GetProperty("response").GetProperty("output").EnumerateArray()
            .Select(item => item.GetProperty("type").GetString())
            .ToArray();
        Assert.Equal(new[] { "message", "function_call" }, kinds);
        Assert.Contains("thinking out loud", completed.Data, StringComparison.Ordinal);
    }
}
