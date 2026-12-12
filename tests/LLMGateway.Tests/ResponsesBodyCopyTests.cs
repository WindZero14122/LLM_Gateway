using System.Text;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class ResponsesBodyCopyTests
{
    [Fact]
    public async Task Large_multiline_events_preserve_empty_lines_and_flush_the_last_frame()
    {
        var data = new string('x', 256 * 1024) + "\n\ntrailing\n";
        var item = new LLMGateway.Providers.ServerSentEvent(data, "output", "id");
        using var stream = new MemoryStream();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" };
        await SseResponseWriter.WriteEventAsync(writer, item, null, CancellationToken.None);
        Assert.Equal(SseResponseWriter.SerializeEvent(item), Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Streaming_replay_is_stored_at_completion_and_only_explicit_capture_keeps_the_tail(bool requireFullResponse)
    {
        const int copyBufferSize = 64 * 1024;
        const string completionEvent = "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_tail\",\"status\":\"completed\",\"output\":[]}}\n\n";
        var comment = ":" + new string('x', copyBufferSize - completionEvent.Length - 2) + "\n";
        var firstCopy = comment + completionEvent;
        Assert.Equal(copyBufferSize, Encoding.UTF8.GetByteCount(firstCopy));

        const string tail = ": trailing bytes after completion\n\n";
        var fullBody = firstCopy + tail;
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(fullBody));
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = responseBody;
        var capture = new ResponsesEndpoint.UsageCapture { RequireFullResponsePayload = requireFullResponse };
        string? replayAtCompletion = null;
        capture.StoreCompletedReplay = (payload, streaming) =>
        {
            Assert.True(streaming);
            replayAtCompletion = payload;
            return true;
        };

        await ResponsesEndpoint.CopyResponsesBodyAsync(
            context,
            content,
            streaming: true,
            cancellationToken: CancellationToken.None,
            capture: capture);

        Assert.True(capture.ReplayStored);
        Assert.Equal(firstCopy, replayAtCompletion);
        Assert.Equal(requireFullResponse ? fullBody : null, capture.ResponsePayload);
        Assert.Equal(fullBody, Encoding.UTF8.GetString(responseBody.ToArray()));
    }

    [Fact]
    public async Task Incremental_replay_keeps_tool_items_and_usage_without_retaining_the_transcript()
    {
        const string delta = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"前置内容\"}\r\n\r\n";
        const string tool = "data: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"function_call\",\"id\":\"fc_fixture\",\"call_id\":\"call_fixture\",\"name\":\"local_tool\",\"arguments\":\"{}\"}}\r\n\r\n";
        const string completed = "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_fixture\",\"status\":\"completed\",\"output\":[],\"usage\":{\"total_tokens\":8}}}\r\n\r\n";
        var payload = delta + tool + completed;
        using var content = new StringContent(payload);
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { Response = { Body = responseBody } };
        var calls = 0;
        var capture = new ResponsesEndpoint.UsageCapture
        {
            StoreCompletedReplay = (_, _) => throw new InvalidOperationException("The legacy mirror was used."),
            StoreSseReplay = snapshot =>
            {
                calls++;
                Assert.Equal("resp_fixture", snapshot.CompletedResponse.GetProperty("id").GetString());
                var done = Assert.Single(snapshot.StreamedOutputItems);
                Assert.Equal("call_fixture", done.GetProperty("call_id").GetString());
                return true;
            }
        };

        await ResponsesEndpoint.CopyResponsesBodyAsync(context, content, true, CancellationToken.None, capture);

        Assert.Equal(1, calls);
        Assert.True(capture.ReplayStored);
        Assert.Null(capture.ResponsePayload);
        Assert.Equal(8L, capture.Tokens.TotalTokens);
        Assert.Equal(payload, Encoding.UTF8.GetString(responseBody.ToArray()));
    }

    [Fact]
    public async Task Incremental_replay_matches_all_records_in_the_completion_write()
    {
        const string payload = """
            data: {"type":"response.completed","response":{"id":"resp_first","status":"completed","output":[]}}

            data: {"type":"response.output_item.done","item":{"type":"function_call","id":"fc_fixture"}}

            data: {"type":"response.completed","response":{"id":"resp_last","status":"completed","output":[]}}

            """ + "\ndata:  [DONE]  \n\n";
        using var content = new StringContent(payload);
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { Response = { Body = responseBody } };
        var capture = new ResponsesEndpoint.UsageCapture
        {
            StoreSseReplay = snapshot =>
            {
                Assert.Equal("resp_last", snapshot.CompletedResponse.GetProperty("id").GetString());
                Assert.Equal("fc_fixture", Assert.Single(snapshot.StreamedOutputItems).GetProperty("id").GetString());
                return true;
            }
        };
        await ResponsesEndpoint.CopyResponsesBodyAsync(context, content, true, CancellationToken.None, capture);
        Assert.True(capture.ReplayStored);
        Assert.Equal(payload, Encoding.UTF8.GetString(responseBody.ToArray()));
    }

    [Fact]
    public async Task Streaming_without_replay_still_observes_terminal_usage()
    {
        const string payload = "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":5,\"output_tokens\":3,\"total_tokens\":8}}}\n\n";
        using var content = new StringContent(payload);
        using var responseBody = new MemoryStream();
        var context = new DefaultHttpContext { Response = { Body = responseBody } };
        var capture = new ResponsesEndpoint.UsageCapture();

        await ResponsesEndpoint.CopyResponsesBodyAsync(context, content, streaming: true, CancellationToken.None, capture);

        Assert.True(capture.Delivery!.Completed);
        Assert.Equal(8L, capture.Tokens.TotalTokens);
        Assert.Null(capture.ResponsePayload);
        Assert.Equal(payload, Encoding.UTF8.GetString(responseBody.ToArray()));
    }
}
