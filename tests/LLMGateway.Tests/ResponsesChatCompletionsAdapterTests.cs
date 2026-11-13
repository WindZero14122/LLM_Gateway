using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using Microsoft.AspNetCore.Http;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class ResponsesChatCompletionsAdapterTests
{
    [Theory]
    [InlineData("timeout", false, 504)]
    [InlineData("io", false, 502)]
    [InlineData("http", false, 502)]
    [InlineData("timeout", true, 200)]
    [InlineData("io", true, 200)]
    [InlineData("http", true, 200)]
    public async Task Streaming_transport_failure_delivers_one_terminal_event(string failure, bool finished, int expectedStatus)
    {
        using var deadline = new CancellationTokenSource();
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var client = new InterruptedClient(failure, finished, deadline);
        var result = await new ResponsesChatCompletionsAdapter(client).ExecuteAsync(context,
            new Provider("p", "Test", "https://example.test/v1"), "{\"model\":\"m\",\"input\":\"hi\",\"stream\":true}",
            "m", "m", "secret", true, deadline.Token);

        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(expectedStatus, result.StatusCode);
        Assert.Equal(finished, result.IsSuccessStatusCode);
        Assert.Equal(body.Replace("\r\n", "\n"), result.Body);
        Assert.Contains("partial", body, StringComparison.Ordinal);
        Assert.DoesNotContain("private transport detail", body, StringComparison.Ordinal);
        Assert.Equal(1, body.Split(finished ? "event: response.completed" : "event: response.failed").Length - 1);
        Assert.DoesNotContain(finished ? "event: response.failed" : "event: response.completed", body, StringComparison.Ordinal);
        if (!finished) Assert.Contains(failure == "timeout" ? "upstream_timeout" : "upstream_stream_incomplete", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_cancellation_does_not_write_a_failure_terminal()
    {
        using var cancellation = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestAborted = cancellation.Token, Response = { Body = new MemoryStream() } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ResponsesChatCompletionsAdapter(new InterruptedClient("timeout", false, cancellation)).ExecuteAsync(context,
                new Provider("p", "Test", "https://example.test/v1"), "{\"model\":\"m\",\"input\":\"hi\",\"stream\":true}",
                "m", "m", "secret", true, cancellation.Token));
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.DoesNotContain("event: response.failed", body, StringComparison.Ordinal);
        Assert.DoesNotContain("event: response.completed", body, StringComparison.Ordinal);
    }

    private sealed class InterruptedClient(string failure, bool finished, CancellationTokenSource cancellation) : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new InterruptedStream(failure, finished, cancellation))
            }));
    }

    private sealed class InterruptedStream(string failure, bool finished, CancellationTokenSource cancellation)
        : MemoryStream(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"},\"finish_reason\":" +
            (finished ? "\"stop\"" : "null") + "}]}\n\n"))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return base.ReadAsync(buffer, cancellationToken);
            if (failure == "timeout") cancellation.Cancel();
            return ValueTask.FromException<int>(failure switch
            {
                "timeout" => new OperationCanceledException("private transport detail", cancellationToken),
                "http" => new HttpRequestException("private transport detail"),
                _ => new IOException("private transport detail")
            });
        }
    }

    [Fact]
    public async Task A_transport_failure_after_trusted_finish_does_not_undo_completion()
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var result = await new ResponsesChatCompletionsAdapter(new TailFailureClient()).ExecuteAsync(context,
            new Provider("p", "Test", "https://example.test/v1"), "{\"model\":\"m\",\"input\":\"hi\",\"stream\":true}", "m", "m", "secret", true);
        Assert.True(result.IsSuccessStatusCode);
        Assert.Contains("response.completed", result.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("response.failed", result.Body!, StringComparison.Ordinal);
    }

    private sealed class TailFailureClient : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TailFailureStream())
            }));
    }

    private sealed class TailFailureStream : MemoryStream
    {
        public TailFailureStream() : base(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\n")) { }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position >= Length ? ValueTask.FromException<int>(new IOException("optional usage tail closed")) : base.ReadAsync(buffer, cancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Streaming_without_a_trusted_finish_fails_instead_of_manufacturing_completion(bool hasDone)
    {
        var client = new FakeUpstreamClient("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"},\"finish_reason\":null}]}\n\n" +
            (hasDone ? "data: [DONE]\n\n" : ""));
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var result = await new ResponsesChatCompletionsAdapter(client).ExecuteAsync(context,
            new Provider("p", "Test", "https://example.test/v1"), "{\"model\":\"m\",\"input\":\"hi\",\"stream\":true}", "m", "m", "secret", true);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(502, result.StatusCode);
        Assert.Contains("response.failed", result.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("response.completed", result.Body!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streaming_completed_response_contains_usage_after_finish_reason()
    {
        var client = new FakeUpstreamClient("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"total_tokens\":12}}\n\n" + "data: [DONE]\n\n");
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var result = await new ResponsesChatCompletionsAdapter(client).ExecuteAsync(context,
            new Provider("p", "Test", "https://example.test/v1"), "{\"model\":\"m\",\"input\":\"hi\",\"stream\":true}", "m", "m", "secret", true);
        Assert.True(result.IsSuccessStatusCode);
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(result.Body!));
        var events = new List<ServerSentEvent>();
        await foreach (var item in ServerSentEvents.ReadAsync(stream)) events.Add(item);
        var terminal = Assert.Single(events, item => item.Event == "response.completed");
        using var json = JsonDocument.Parse(terminal.Data);
        Assert.Equal(10, json.RootElement.GetProperty("response").GetProperty("usage").GetProperty("input_tokens").GetInt64());
        Assert.Equal(10, result.Tokens.InputTokens);
    }

    [Fact]
    public async Task Non_stream_responses_request_is_executed_as_chat_and_converted_back()
    {
        var client = new FakeUpstreamClient("""
            {"id":"chatcmpl_1","created":1700000000,"choices":[{"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}
            """);
        var adapter = new ResponsesChatCompletionsAdapter(client);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("p", "Provider", "https://example.test/v1");

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"input\":\"Hi\"}",
            "public-model",
            "upstream-model",
            "secret",
            streaming: false);

        context.Response.Body.Position = 0;
        using var response = JsonDocument.Parse(await new StreamReader(context.Response.Body).ReadToEndAsync());
        using var upstream = JsonDocument.Parse(client.Payloads.Single());
        Assert.Equal(200, result.StatusCode);
        Assert.Equal("hello", response.RootElement.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("upstream-model", upstream.RootElement.GetProperty("model").GetString());
        Assert.Equal("Hi", upstream.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal(4, result.Tokens.TotalTokens);
    }

    [Fact]
    public async Task Streaming_chat_chunks_are_written_as_responses_events()
    {
        var client = new FakeUpstreamClient("data: {\"id\":\"chatcmpl_1\",\"choices\":[{\"delta\":{\"content\":\"hello\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
        var adapter = new ResponsesChatCompletionsAdapter(client);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("p", "Provider", "https://example.test/v1");

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"stream\":true,\"input\":\"Hi\"}",
            "public-model",
            "upstream-model",
            "secret",
            streaming: true);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("response.output_text.delta", body, StringComparison.Ordinal);
        Assert.Contains("response.completed", body, StringComparison.Ordinal);
        Assert.Contains("hello", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Codex_namespaced_tool_crosses_gateway_and_returns_dispatchable_stream_events()
    {
        var client = new FakeUpstreamClient("""
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1"}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"gateway_tool_0","arguments":"{\"cmd\":\"dir\"}"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}

            data: [DONE]

            """);
        var adapter = new ResponsesChatCompletionsAdapter(client);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("p", "Provider", "https://example.test/v1");
        const string request = """
            {"model":"public-model","stream":true,"input":"list files","tools":[
              {"type":"namespace","name":"functions","tools":[{"type":"function","name":"exec_command","parameters":{"type":"object"}}]}
            ]}
            """;

        var result = await adapter.ExecuteAsync(context, provider, request, "public-model", "upstream-model", "secret", streaming: true);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        using var upstream = JsonDocument.Parse(client.Payloads.Single());
        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal("gateway_tool_0", upstream.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Contains("response.output_item.done", body, StringComparison.Ordinal);
        Assert.Contains("\"namespace\":\"functions\"", body, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"exec_command\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"name\":\"\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Codex_additional_tools_are_registered_and_dispatched()
    {
        var client = new FakeUpstreamClient("""
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1"}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"gateway_tool_0","arguments":"{\"input\":\"print(1)\"}"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}

            data: [DONE]

            """);
        var adapter = new ResponsesChatCompletionsAdapter(client);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("p", "Provider", "https://example.test/v1");
        const string request = """
            {
              "model":"public-model",
              "stream":true,
              "input":[
                {
                  "type":"additional_tools",
                  "role":"developer",
                  "tools":[
                    {"type":"namespace","name":"functions","tools":[
                      {"type":"custom","name":"exec","description":"Run code."}
                    ]}
                  ]
                },
                {"type":"message","role":"user","content":[{"type":"input_text","text":"run it"}]}
              ]
            }
            """;

        var result = await adapter.ExecuteAsync(context, provider, request, "public-model", "upstream-model", "secret", streaming: true);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        using var upstream = JsonDocument.Parse(client.Payloads.Single());
        var tool = Assert.Single(upstream.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("gateway_tool_0", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.True(result.IsSuccessStatusCode);
        Assert.Contains("\"namespace\":\"functions\"", body, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"exec\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("additional_tools", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Responses_function_call_metadata_is_not_emitted_until_name_and_id_are_available()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model");
        _ = adapter.Start().ToArray();

        var added = adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.added","output_index":0,"item":{"type":"function_call","arguments":""}}"""));
        var delta = adapter.Convert(new ServerSentEvent("""{"type":"response.function_call_arguments.delta","output_index":0,"delta":"[1]"}"""));
        var done = adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.done","output_index":0,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"get_weather","arguments":"[1]"}}"""));

        Assert.Empty(added);
        Assert.Empty(delta);
        var chunks = done.Select(static item => JsonDocument.Parse(item.Data)).ToArray();
        Assert.Equal(2, chunks.Length);
        var toolCall = chunks[0].RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0];
        Assert.Equal("call_1", toolCall.GetProperty("id").GetString());
        Assert.Equal("get_weather", toolCall.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("[1]", chunks[1].RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
        foreach (var chunk in chunks)
        {
            chunk.Dispose();
        }
    }

    [Fact]
    public void Responses_function_call_arguments_done_flushes_buffered_arguments_after_metadata()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model");
        _ = adapter.Start().ToArray();

        _ = adapter.Convert(new ServerSentEvent("""{"type":"response.function_call_arguments.delta","output_index":0,"item_id":"fc_1","delta":"[1"}"""));
        var done = adapter.Convert(new ServerSentEvent("""{"type":"response.function_call_arguments.done","output_index":0,"item_id":"fc_1","arguments":"[1]"}"""));
        var added = adapter.Convert(new ServerSentEvent("""{"type":"response.output_item.added","output_index":0,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"get_weather"}}"""));

        Assert.Empty(done);
        var chunks = added.Select(static item => JsonDocument.Parse(item.Data)).ToArray();
        Assert.Equal(2, chunks.Length);
        Assert.Equal("call_1", chunks[0].RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("[1]", chunks[1].RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
        foreach (var chunk in chunks)
        {
            chunk.Dispose();
        }
    }

    [Fact]
    public void Missing_function_call_metadata_fails_without_emitting_invalid_tool_json()
    {
        var adapter = new ResponsesChatCompletionStreamAdapter("public-model");
        _ = adapter.Start().ToArray();

        _ = adapter.Convert(new ServerSentEvent("{\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"function_call\"}}"));
        var result = adapter.Convert(new ServerSentEvent("{\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"name\":\"\",\"id\":\"\",\"arguments\":\"{}\"}}"));

        Assert.True(adapter.HasError);
        var error = Assert.Single(result, static item => item.Event == "error");
        Assert.Contains("name and call_id/id", error.Data, StringComparison.Ordinal);
        Assert.DoesNotContain("tool_calls", string.Join("\n", result.Select(static item => item.Data)), StringComparison.Ordinal);
    }

    private sealed class FakeUpstreamClient(string body) : IUpstreamClient
    {
        public List<string> Payloads { get; } = [];

        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            Payloads.Add(request.RawJson);
            var message = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, request.IsStreaming ? "text/event-stream" : "application/json")
            };
            return Task.FromResult(new UpstreamResponse(message));
        }
    }
}
