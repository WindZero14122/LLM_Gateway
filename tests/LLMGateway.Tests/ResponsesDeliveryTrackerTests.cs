using System.Text;
using System.Text.Json;
using LLMGateway.Core.Usage;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class ResponsesDeliveryTrackerTests
{
    private const string Complete = "event: response.completed\r\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"error\":null,\"usage\":{\"input_tokens\":100,\"output_tokens\":7,\"total_tokens\":107,\"input_tokens_details\":{\"cached_tokens\":80}}}}\r\n\r\n";

    [Fact]
    public void Completed_event_survives_client_abort_and_late_transport_failure()
    {
        var tracker = new ResponsesDeliveryTracker(true);
        // Includes Unicode and splits all multibyte sequences and SSE delimiters.
        foreach (var b in Encoding.UTF8.GetBytes("data: {\"type\":\"response.output_text.delta\",\"delta\":\"你好\"}\n\n" + Complete))
            tracker.Append(new[] { b });
        Assert.True(tracker.Completed);
        Assert.False(tracker.Failed);
        Assert.Equal(200, tracker.ResolveStatus(200, clientAborted: true, transportFailure: 504));
        Assert.Equal(107, tracker.Tokens.TotalTokens);
        Assert.Equal(80, tracker.Tokens.CachedReadTokens);
    }

    [Fact]
    public void Observe_frame_receives_only_complete_parsed_sse_data_events()
    {
        var observedTypes = new List<string?>();
        var tracker = new ResponsesDeliveryTracker(true, root =>
        {
            observedTypes.Add(root.TryGetProperty("type", out var type) ? type.GetString() : null);
        });
        const string stream =
            "data: {\"type\":\"response.output_item.done\",\"item\":{}}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n" +
            "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\"}}\n\n";

        foreach (var chunk in Encoding.UTF8.GetBytes(stream).Chunk(3))
        {
            tracker.Append(chunk);
        }

        Assert.Equal(new string?[] { "response.output_item.done", "response.completed", "response.failed" }, observedTypes);
        Assert.True(tracker.Completed);
        Assert.True(tracker.Failed);
    }

    [Fact]
    public void Replay_parse_failure_tracks_frames_rejected_by_the_legacy_replay_parser()
    {
        var tracker = new ResponsesDeliveryTracker(true);
        tracker.Append(Encoding.UTF8.GetBytes(
            "data: {\"type\":\"response.completed\",\n" +
            "data: \"response\":{\"status\":\"completed\"}}\n\n"));

        Assert.True(tracker.Completed);
        Assert.True(tracker.ReplayPayloadInvalid);
    }

    [Fact]
    public void Replay_accumulator_releases_a_completed_snapshot_and_stays_closed()
    {
        var accumulator = new ResponsesReplayAccumulator();
        using var item = JsonDocument.Parse("""{"type":"message","id":"item"}""");
        using var completed = JsonDocument.Parse("""{"type":"response.completed","response":{"status":"completed"}}""");
        accumulator.ObserveFrame(item.RootElement);
        accumulator.ObserveFrame(completed.RootElement);
        Assert.NotNull(accumulator.SnapshotAtCompletion);

        accumulator.Release();
        accumulator.ObserveFrame(completed.RootElement);

        Assert.Null(accumulator.SnapshotAtCompletion);
    }

    [Theory]
    [InlineData("response.failed", "failed")]
    [InlineData("response.incomplete", "incomplete")]
    [InlineData("error", null)]
    [InlineData("response.completed", "failed")]
    public void Explicit_error_or_incomplete_is_never_success(string type, string? status)
    {
        var tracker = new ResponsesDeliveryTracker(true);
        tracker.Append(Encoding.UTF8.GetBytes($"data: {{\"type\":\"{type}\",\"response\":{{\"status\":\"{status}\"}}}}\n\n"));
        Assert.True(tracker.Failed);
        Assert.Equal(502, tracker.ResolveStatus(200, clientAborted: true));
    }

    [Theory]
    [InlineData("data: [DONE]\n\n")]
    [InlineData("data: {\"type\":\"response.output_text.delta\",\"delta\":\"response.completed\"}\n\n")]
    [InlineData("data: {\"type\":\"response.completed\",\"response\":{}}\n")]
    [InlineData("data: {broken}\n\n")]
    public void Missing_terminal_event_is_failed_or_cancelled_not_http_success(string stream)
    {
        var tracker = new ResponsesDeliveryTracker(true);
        tracker.Append(Encoding.UTF8.GetBytes(stream));
        tracker.Finish(Encoding.UTF8.GetBytes(stream));
        Assert.False(tracker.Completed);
        Assert.Equal(502, tracker.ResolveStatus(200, false));
        Assert.Equal(499, tracker.ResolveStatus(200, true));
        Assert.Equal(504, tracker.ResolveStatus(200, false, 504));
    }

    [Fact]
    public void Multiline_data_and_event_type_are_supported()
    {
        var tracker = new ResponsesDeliveryTracker(true);
        tracker.Append(Encoding.UTF8.GetBytes("event: response.completed\ndata: {\"response\":\ndata: {\"status\":\"completed\",\"error\":null}}\n\n"));
        Assert.True(tracker.Completed);
        Assert.Equal(200, tracker.ResolveStatus(200, false));
    }

    [Theory]
    [InlineData("completed", 200)]
    [InlineData("failed", 502)]
    [InlineData("incomplete", 502)]
    [InlineData("in_progress", 502)]
    public void Json_status_controls_completion_without_requiring_usage(string status, int expected)
    {
        var tracker = new ResponsesDeliveryTracker(false);
        tracker.Finish(Encoding.UTF8.GetBytes($"{{\"status\":\"{status}\",\"error\":null}}"));
        Assert.Equal(expected, tracker.ResolveStatus(200, false));
        Assert.Equal(UsageTokens.Unknown, tracker.Tokens);
    }

    [Fact]
    public void Conflicting_sse_name_and_json_type_cannot_mask_an_error()
    {
        var tracker = new ResponsesDeliveryTracker(true);
        tracker.Append(Encoding.UTF8.GetBytes("event: response.failed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n"));
        Assert.True(tracker.Failed);
        Assert.False(tracker.Completed);
        Assert.Equal(502, tracker.ResolveStatus(200, false));
    }

    [Fact]
    public void Http_error_and_late_protocol_error_cannot_be_masked_by_completion()
    {
        var tracker = new ResponsesDeliveryTracker(true);
        tracker.Append(Encoding.UTF8.GetBytes(Complete));
        Assert.Equal(429, tracker.ResolveStatus(429, false));
        tracker.Append(Encoding.UTF8.GetBytes("data: {\"type\":\"error\",\"message\":\"bad\"}\n\n"));
        Assert.Equal(502, tracker.ResolveStatus(200, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Copy_captures_usage_when_upstream_disconnects_after_completed(bool complete)
    {
        var payload = complete ? Complete : "data: {\"type\":\"response.output_text.delta\",\"delta\":\"hi\"}\n\n";
        using var content = new StreamContent(new InterruptedStream(Encoding.UTF8.GetBytes(payload)));
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var capture = new ResponsesEndpoint.UsageCapture { RequireFullResponsePayload = true };
        await Assert.ThrowsAsync<IOException>(() => ResponsesEndpoint.CopyResponsesBodyAsync(context, content, true, default, capture));
        Assert.Equal(complete ? 200 : 502, capture.Delivery!.ResolveStatus(200, false, 502));
        Assert.Equal(complete ? 107L : null, capture.Tokens.TotalTokens);
        Assert.Equal(payload, capture.ResponsePayload);
    }

    [Fact]
    public async Task Streaming_copy_flushes_delta_before_next_upstream_read_and_flushes_completion()
    {
        const string delta = "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"hi\"}\n\n";
        var upstream = new BlockingAfterFirstReadStream(Encoding.UTF8.GetBytes(delta), Encoding.UTF8.GetBytes(Complete));
        using var content = new StreamContent(upstream);
        var downstream = new FlushCountingStream();
        var context = new DefaultHttpContext { Response = { Body = downstream } };
        var capture = new ResponsesEndpoint.UsageCapture();

        var copy = ResponsesEndpoint.CopyResponsesBodyAsync(context, content, true, default, capture);
        await upstream.SecondReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(copy.IsCompleted);
        Assert.Equal(1, downstream.FlushCount);
        Assert.Equal(delta, Encoding.UTF8.GetString(downstream.ToArray()));

        upstream.ReleaseSecondRead.TrySetResult();
        await copy;

        Assert.Equal(delta + Complete, Encoding.UTF8.GetString(downstream.ToArray()));
        Assert.True(downstream.FlushCount >= 2);
        Assert.True(capture.Delivery!.Completed);
    }

    [Fact]
    public async Task Non_streaming_copy_does_not_force_flushes()
    {
        const string payload = "{\"status\":\"completed\",\"error\":null}";
        using var content = new StringContent(payload);
        var downstream = new FlushCountingStream();
        var context = new DefaultHttpContext { Response = { Body = downstream } };
        var capture = new ResponsesEndpoint.UsageCapture();

        await ResponsesEndpoint.CopyResponsesBodyAsync(context, content, false, default, capture);

        Assert.Equal(0, downstream.FlushCount);
        Assert.Equal(payload, Encoding.UTF8.GetString(downstream.ToArray()));
    }

    [Fact]
    public async Task Failed_downstream_write_does_not_count_unsent_completion()
    {
        using var content = new StringContent(Complete);
        var context = new DefaultHttpContext { Response = { Body = new RejectWritesStream() } };
        var capture = new ResponsesEndpoint.UsageCapture();
        await Assert.ThrowsAsync<IOException>(() => ResponsesEndpoint.CopyResponsesBodyAsync(context, content, true, default, capture));
        Assert.False(capture.Delivery!.Completed);
        Assert.Equal(UsageTokens.Unknown, capture.Tokens);
        Assert.Equal(502, capture.Delivery.ResolveStatus(200, false, 502));
    }

    [Theory]
    [InlineData(null, 504, 1)]
    [InlineData("response.completed", 200, 0)]
    [InlineData("response.failed", 502, 0)]
    public async Task Finalize_committed_stream_settles_provider_outcome_before_any_gateway_abort(string? terminal, int expected, int abortCount)
    {
        var tracker = new ResponsesDeliveryTracker(true);
        var frame = terminal switch
        {
            "response.completed" => Complete,
            "response.failed" => "data: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\"}}\n\n",
            _ => "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n"
        };
        tracker.Append(Encoding.UTF8.GetBytes(frame));
        var capture = new ResponsesEndpoint.UsageCapture { Delivery = tracker, TransportFailureCode = 504 };
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new CommittedStreamResponse());
        var lifetime = new AbortingStreamLifetime();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        var settled = 0;

        await ResponsesEndpoint.FinalizeDirectStreamingDeliveryAsync(context, capture, directDelivery: true, () =>
        {
            settled = tracker.ResolveStatus(context.Response.StatusCode, context.RequestAborted.IsCancellationRequested,
                capture.TransportFailureCode);
            return Task.CompletedTask;
        });

        Assert.Equal(expected, settled);
        Assert.Equal(abortCount, lifetime.AbortCount);
    }

    [Fact]
    public async Task Finalize_uncommitted_empty_stream_returns_a_safe_json_error()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services, Response = { Body = body } };
        var capture = new ResponsesEndpoint.UsageCapture { Delivery = new ResponsesDeliveryTracker(true) };
        var settled = 0;

        await ResponsesEndpoint.FinalizeDirectStreamingDeliveryAsync(context, capture, directDelivery: true, () =>
        {
            settled = context.Response.StatusCode;
            return Task.CompletedTask;
        });

        Assert.Equal(502, settled);
        Assert.Contains("upstream_stream_incomplete", Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);
    }

    private sealed class CommittedStreamResponse : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class AbortingStreamLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public int AbortCount { get; private set; }
        public void Abort()
        {
            AbortCount++;
            RequestAborted = new CancellationToken(canceled: true);
        }
    }

    private sealed class InterruptedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position >= Length ? ValueTask.FromException<int>(new IOException("synthetic upstream disconnect")) : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class BlockingAfterFirstReadStream(byte[] firstChunk, byte[] secondChunk) : Stream
    {
        private int _readCount;
        public TaskCompletionSource SecondReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ReadCoreAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var read = Interlocked.Increment(ref _readCount);
            if (read == 1)
            {
                return Copy(firstChunk, buffer.Span);
            }

            if (read == 2)
            {
                SecondReadStarted.TrySetResult();
                await ReleaseSecondRead.Task.WaitAsync(cancellationToken);
                return Copy(secondChunk, buffer.Span);
            }

            return 0;
        }

        private static int Copy(byte[] source, Span<byte> destination)
        {
            var count = Math.Min(source.Length, destination.Length);
            source.AsSpan(0, count).CopyTo(destination);
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            ReleaseSecondRead.TrySetResult();
            base.Dispose(disposing);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FlushCountingStream : MemoryStream
    {
        public int FlushCount { get; private set; }
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class RejectWritesStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("synthetic client disconnect"));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException(new IOException("synthetic client disconnect"));
    }
}
