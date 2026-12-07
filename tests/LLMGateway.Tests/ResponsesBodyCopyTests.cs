using System.Text;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class ResponsesBodyCopyTests
{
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
