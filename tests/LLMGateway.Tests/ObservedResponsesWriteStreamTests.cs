using System.Text;
using LLMGateway.Server;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ObservedResponsesWriteStreamTests
{
    private const string CompleteEvent = "event: response.completed\r\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null,\"usage\":{\"input_tokens\":10,\"output_tokens\":2,\"total_tokens\":12}}}\r\n\r\n";

    [Fact]
    public async Task WriteAsync_ByteMemory_AppendsToTrackerAndFlushes()
    {
        using var inner = new MemoryStream();
        var tracker = new ResponsesDeliveryTracker(streaming: true);
        await using (var observed = new ObservedResponsesWriteStream(inner, tracker))
        {
            var bytes = Encoding.UTF8.GetBytes(CompleteEvent);
            await observed.WriteAsync(bytes.AsMemory());
        }

        Assert.True(tracker.Completed);
        Assert.False(tracker.Failed);
        Assert.Equal(12, tracker.Tokens.TotalTokens);
        Assert.Equal(CompleteEvent, Encoding.UTF8.GetString(inner.ToArray()));
    }

    [Fact]
    public async Task WriteAsync_ByteArray_AppendsToTracker()
    {
        using var inner = new MemoryStream();
        var tracker = new ResponsesDeliveryTracker(streaming: true);
        await using (var observed = new ObservedResponsesWriteStream(inner, tracker))
        {
            var bytes = Encoding.UTF8.GetBytes(CompleteEvent);
            await observed.WriteAsync(bytes, 0, bytes.Length);
        }

        Assert.True(tracker.Completed);
        Assert.False(tracker.Failed);
        Assert.Equal(12, tracker.Tokens.TotalTokens);
    }

    [Fact]
    public void SynchronousWrite_AppendsToTracker()
    {
        using var inner = new MemoryStream();
        var tracker = new ResponsesDeliveryTracker(streaming: true);
        using (var observed = new ObservedResponsesWriteStream(inner, tracker))
        {
            var bytes = Encoding.UTF8.GetBytes(CompleteEvent);
            observed.Write(bytes, 0, bytes.Length);
        }

        Assert.True(tracker.Completed);
        Assert.False(tracker.Failed);
        Assert.Equal(12, tracker.Tokens.TotalTokens);
    }

    [Fact]
    public async Task InnerWriteFailure_DoesNotAppendToTracker()
    {
        var failing = new FailingStream();
        var tracker = new ResponsesDeliveryTracker(streaming: true);
        await using var observed = new ObservedResponsesWriteStream(failing, tracker);

        var bytes = Encoding.UTF8.GetBytes(CompleteEvent);
        await Assert.ThrowsAsync<IOException>(() => observed.WriteAsync(bytes.AsMemory()).AsTask());

        Assert.False(tracker.Completed);
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("simulated failure"));
    }
}
