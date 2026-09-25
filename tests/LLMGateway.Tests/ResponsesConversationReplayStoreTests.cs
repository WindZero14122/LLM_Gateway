using System.Text.Json;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesConversationReplayStoreTests
{
    [Fact]
    public void Replays_tool_call_and_result_when_conversation_switches_to_chat_model()
    {
        var store = CreateStore();
        const string firstRequest = """{"model":"gateway/gpt","instructions":"Be concise","input":"Find the weather","tools":[{"type":"function","name":"weather","parameters":{"type":"object"}}]}""";
        const string firstResponse = """{"id":"resp_tool","object":"response","status":"completed","output":[{"type":"function_call","id":"fc_item","call_id":"call_weather","name":"weather","arguments":"{\"city\":\"Oslo\"}"}]}""";
        Assert.True(store.TryStoreCompleted(firstRequest, firstResponse, streaming: false, "codex/gpt"));

        const string toolRequest = """{"model":"gateway/gpt","previous_response_id":"resp_tool","input":[{"type":"function_call_output","call_id":"call_weather","output":"-2 C"}]}""";
        const string toolResponse = """{"id":"resp_after_tool","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"It is -2 C."}]}]}""";
        Assert.True(store.TryStoreCompleted(toolRequest, toolResponse, streaming: false, "codex/gpt"));

        const string nextRequest = """{"model":"third-party/model","previous_response_id":"resp_after_tool","input":"And tomorrow?"}""";
        var prepared = store.PrepareRequest(nextRequest, "provider/model", statelessUpstream: true);
        using var json = JsonDocument.Parse(prepared);
        var root = json.RootElement;
        Assert.False(root.TryGetProperty("previous_response_id", out _));
        var input = root.GetProperty("input");
        Assert.Equal(6, input.GetArrayLength());
        Assert.Equal("system", input[0].GetProperty("role").GetString());
        Assert.Equal("Find the weather", input[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        Assert.Equal("call_weather", input[2].GetProperty("call_id").GetString());
        Assert.Equal("function_call_output", input[3].GetProperty("type").GetString());
        Assert.Equal("call_weather", input[3].GetProperty("call_id").GetString());
        Assert.Equal("It is -2 C.", input[4].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("And tomorrow?", input[5].GetProperty("content")[0].GetProperty("text").GetString());

        using var chat = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(prepared, "upstream-model"));
        var messages = chat.RootElement.GetProperty("messages");
        Assert.Contains(messages.EnumerateArray(), message =>
            message.TryGetProperty("tool_calls", out var calls) && calls[0].GetProperty("id").GetString() == "call_weather");
        Assert.Contains(messages.EnumerateArray(), message =>
            message.TryGetProperty("tool_call_id", out var callId) && callId.GetString() == "call_weather" &&
            message.GetProperty("content").GetString() == "-2 C");
    }

    [Fact]
    public void Keeps_native_previous_response_id_only_when_route_is_unchanged()
    {
        var store = CreateStore();
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"hello"}""",
            """{"id":"resp_1","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hi"}]}]}""",
            streaming: false,
            "provider/model"));

        const string continuation = """{"model":"m","previous_response_id":"resp_1","input":"again"}""";
        Assert.Equal(continuation, store.PrepareRequest(continuation, "provider/model", statelessUpstream: false));
        var switched = store.PrepareRequest(continuation, "other/model", statelessUpstream: false);
        using var json = JsonDocument.Parse(switched);
        Assert.False(json.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.Equal(3, json.RootElement.GetProperty("input").GetArrayLength());
    }

    [Fact]
    public void Replays_array_instructions_when_switching_upstream()
    {
        var store = CreateStore();
        const string request = """{"model":"m","instructions":[{"type":"message","role":"developer","content":[{"type":"input_text","text":"Follow the project rules."}]}],"input":"question"}""";
        Assert.True(store.TryStoreCompleted(
            request,
            Response("resp_instructions", "answer"),
            streaming: false,
            "gateway/oauth/gpt"));

        var prepared = store.PrepareRequest(
            """{"model":"vendor/model","previous_response_id":"resp_instructions","input":"follow-up"}""",
            "vendor/model/chat",
            statelessUpstream: true);
        using var document = JsonDocument.Parse(prepared);
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("instructions", out _));
        Assert.Equal("developer", root.GetProperty("input")[0].GetProperty("role").GetString());
        Assert.Equal("Follow the project rules.", root.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("question", root.GetProperty("input")[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("follow-up", root.GetProperty("input")[3].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void Fails_closed_for_missing_expired_and_evicted_history()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new ResponsesConversationReplayStore(1, 1024, 1024, 8, TimeSpan.FromMinutes(5), () => now);
        var first = """{"model":"m","input":"one"}""";
        Assert.True(store.TryStoreCompleted(first, Response("resp_1", "one"), false, "p/m"));
        var next = """{"model":"m","input":"two"}""";
        Assert.True(store.TryStoreCompleted(next, Response("resp_2", "two"), false, "p/m"));
        var evicted = Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_1","input":"next"}""", "p/m", true));
        Assert.Equal("previous_response_unavailable", evicted.Code);

        now += TimeSpan.FromMinutes(6);
        var expired = Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_2","input":"next"}""", "p/m", true));
        Assert.Equal("previous_response_unavailable", expired.Code);
    }

    [Fact]
    public void Does_not_share_response_history_between_local_api_key_partitions()
    {
        var store = CreateStore();
        Assert.True(store.TryStoreCompleted(
            """{"model":"m","input":"private question"}""",
            Response("resp_partitioned", "private answer"),
            streaming: false,
            "provider/model",
            "credential-a"));

        var exception = Assert.Throws<ProtocolAdapterException>(() => store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_partitioned","input":"continue"}""",
            "provider/model",
            statelessUpstream: true,
            "credential-b"));

        Assert.Equal("previous_response_unavailable", exception.Code);
        var sameCredential = store.PrepareRequest(
            """{"model":"m","previous_response_id":"resp_partitioned","input":"continue"}""",
            "provider/model",
            statelessUpstream: true,
            "credential-a");
        Assert.Contains("private answer", sameCredential, StringComparison.Ordinal);
    }

    [Fact]
    public void Captures_completed_streaming_response_and_skips_opaque_reasoning()
    {
        var store = CreateStore();
        const string request = """{"model":"m","input":"question"}""";
        const string stream = """
            data: {"type":"response.output_item.done","item":{"type":"reasoning","id":"r1","encrypted_content":"opaque"}}

            data: {"type":"response.output_item.done","item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}}

            data: {"type":"response.completed","response":{"id":"resp_stream","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"opaque"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}]}}

            """;

        Assert.True(store.TryStoreCompleted(request, stream, streaming: true, "p/m"));
        var prepared = store.PrepareRequest("""{"model":"other","previous_response_id":"resp_stream","input":"next"}""", "other/m", true);
        using var json = JsonDocument.Parse(prepared);
        var content = json.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(3, content.Length);
        Assert.Equal("question", content[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("answer", content[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("next", content[2].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("encrypted_content", prepared, StringComparison.Ordinal);
    }

    private static ResponsesConversationReplayStore CreateStore()
        => new(16, 1024 * 1024, 256 * 1024, 16, TimeSpan.FromHours(1), () => DateTimeOffset.UtcNow);

    private static string Response(string id, string text)
        => $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{{text}}"}]}]}""";
}
