using System.Text;
using LLMGateway.Core.Usage;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;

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
        var capture = new ResponsesEndpoint.UsageCapture();
        await Assert.ThrowsAsync<IOException>(() => ResponsesEndpoint.CopyResponsesBodyAsync(context, content, true, default, capture));
        Assert.Equal(complete ? 200 : 502, capture.Delivery!.ResolveStatus(200, false, 502));
        Assert.Equal(complete ? 107L : null, capture.Tokens.TotalTokens);
        Assert.Equal(payload, capture.ResponsePayload);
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

    private sealed class InterruptedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position >= Length ? ValueTask.FromException<int>(new IOException("synthetic upstream disconnect")) : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class RejectWritesStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("synthetic client disconnect"));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException(new IOException("synthetic client disconnect"));
    }
}
