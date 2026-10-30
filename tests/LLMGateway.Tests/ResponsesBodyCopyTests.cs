using System.Text;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class ResponsesBodyCopyTests
{
    [Fact]
    public async Task Streaming_replay_is_stored_at_completion_and_final_capture_includes_later_tail_bytes()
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
        var capture = new ResponsesEndpoint.UsageCapture();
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
        Assert.Equal(fullBody, capture.ResponsePayload);
        Assert.Equal(fullBody, Encoding.UTF8.GetString(responseBody.ToArray()));
    }
}
