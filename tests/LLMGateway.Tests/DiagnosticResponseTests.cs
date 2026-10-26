using System.Text;
using System.Text.Json;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Server.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class DiagnosticResponseTests
{
    [Theory]
    [InlineData("/v1/responses", 429, "{\"error\":{\"message\":\"rate limited\",\"code\":\"rate_limit\",\"type\":\"rate_limit_error\",\"param\":null},\"extra\":1}")]
    [InlineData("/v1/messages", 400, "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"bad request\"}}")]
    [InlineData("/v1/responses", 200, "{\"status\":\"failed\",\"error\":{\"code\":\"server_error\",\"message\":\"upstream failure\"}}")]
    public async Task Json_errors_keep_original_protocol_fields_and_add_the_same_code(string path, int status, string body)
    {
        var (ctx, store, session, output) = Fixture(path, status, "application/json");
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(body));
        await stream.CompleteAsync();
        var rewritten = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains(session.TraceId, rewritten);
        Assert.Equal(status, ctx.Response.StatusCode);
        using var original = JsonDocument.Parse(body);
        using var actual = JsonDocument.Parse(rewritten);
        foreach (var prop in original.RootElement.GetProperty("error").EnumerateObject().Where(p => p.Name != "message"))
            Assert.Equal(prop.Value.GetRawText(), actual.RootElement.GetProperty("error").GetProperty(prop.Name).GetRawText());
        Assert.Single(store.Records);
    }

    [Fact]
    public async Task Fragmented_utf8_sse_preserves_success_frames_and_marks_error_frame()
    {
        const string success = "event: response.output_text.delta\r\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"你好\"}\r\n\r\n";
        const string failure = "event: response.failed\r\ndata: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"server_error\",\"message\":\"failed\"}}}\r\n\r\n";
        var (ctx, store, session, output) = Fixture("/v1/responses", 200, "text/event-stream");
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        foreach (var value in Encoding.UTF8.GetBytes(success + failure)) await stream.WriteAsync(new byte[] { value });
        await stream.CompleteAsync();
        var text = Encoding.UTF8.GetString(output.ToArray());
        Assert.StartsWith(success, text);
        Assert.Contains(session.TraceId, text);
        Assert.True(session.Failed);
        Assert.Single(store.Records);
        Assert.Equal(502, store.Records[0].StatusCode);
    }

    [Theory]
    [InlineData("application/json", "{\"status\":\"completed\",\"output\":[]}")]
    [InlineData("text/event-stream", "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n")]
    [InlineData("text/event-stream", "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")]
    public async Task Success_is_byte_identical_and_does_not_write_a_record(string mediaType, string body)
    {
        var (ctx, store, session, output) = Fixture("/v1/responses", 200, mediaType);
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(body));
        await stream.CompleteAsync();
        Assert.Equal(body, Encoding.UTF8.GetString(output.ToArray()));
        Assert.Empty(store.Records);
    }

    [Fact]
    public async Task Unexpected_eof_returns_a_stream_error_with_code()
    {
        var (ctx, store, session, output) = Fixture("/v1/chat/completions", 200, "text/event-stream");
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        await stream.WriteAsync(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\n"));
        await stream.CompleteAsync();
        Assert.Contains("upstream_stream_failed", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Contains(session.TraceId, Encoding.UTF8.GetString(output.ToArray()));
        Assert.Single(store.Records);
    }

    [Fact]
    public async Task Save_failure_is_visible_without_replacing_original_error()
    {
        var (ctx, store, session, output) = Fixture("/v1/responses", 403, "application/json");
        store.FailWrites = true;
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"error\":{\"code\":\"denied\",\"message\":\"denied\"}}"));
        await stream.CompleteAsync();
        var text = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains(session.TraceId, text);
        Assert.Contains("denied", text);
        // JSON escapes non-ASCII by default.
        using var document = JsonDocument.Parse(text);
        Assert.Contains("诊断记录未保存", document.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Configuration_projection_excludes_bodies_credentials_and_opaque_state()
    {
        var (_, store, session, _) = Fixture("/v1/responses", 400, "application/json");
        session.CaptureRequest("""{"model":"test","reasoning":{"effort":"high"},"input":[{"type":"message","content":"PRIVATE_PROMPT"},{"type":"reasoning","encrypted_content":"OPAQUE_SECRET"}],"tools":[{"type":"function","name":"PRIVATE_TOOL","parameters":{"secret":"PRIVATE_PARAMETER"}}],"authorization":"Bearer PRIVATE_TOKEN","metadata":{"private":"PRIVATE_METADATA"}}""", "downstream");
        var callback = session.BeginAttempt("ApiKey", "https://user:password@example.com/private-key-path?api_key=PRIVATE_KEY", "test", "Responses", "{\"model\":\"test\",\"temperature\":0.8}");
        callback!(429, 17, "limited", "upstream-trace");
        session.Fail(429, "limited");
        await session.SaveAsync();
        var text = JsonSerializer.Serialize(Assert.Single(store.Records));
        Assert.DoesNotContain("PRIVATE_", text);
        Assert.DoesNotContain("OPAQUE_SECRET", text);
        Assert.DoesNotContain("password", text);
        Assert.DoesNotContain("private-key-path", text);
        Assert.Contains("upstream-trace", text);
        Assert.Contains("high", text);
        Assert.Contains("0.8", text);
    }

    [Fact]
    public async Task Replay_rejection_captures_safe_type_and_agent_content_counts_without_values()
    {
        var (_, store, session, _) = Fixture("/v1/responses", 409, "application/json");
        const string request = """{"input":[{"type":"message","content":"PRIVATE_USER_TEXT"},{"type":"agent_message","author":"PRIVATE_AUTHOR","recipient":"PRIVATE_RECIPIENT","content":[{"type":"input_text","text":"PRIVATE_AGENT_TEXT"},{"type":"encrypted_content","encrypted_content":"PRIVATE_CIPHERTEXT"}]},{"type":"vendor_unknown_PRIVATE_TYPE","payload":"PRIVATE_UNKNOWN_PAYLOAD"}]}""";
        session.CaptureRequest(request, "downstream");
        session.CaptureReplayRejected(request, new LLMGateway.Providers.Protocols.ProtocolAdapterException(
            "unsupported_conversation_replay", "PRIVATE_EXCEPTION_TEXT", "input[1].type"));
        await session.SaveAsync();

        var record = Assert.Single(store.Records);
        Assert.Equal("replay_prepare", record.FailureStage);
        Assert.Equal("input[1].type", record.Configuration["replay.reject.parameter"]);
        Assert.Equal("agent_message", record.Configuration["replay.reject.input_type"]);
        Assert.Equal("False", record.Configuration["replay.reject.upstream_sent"]);
        Assert.Equal("1", record.Configuration["replay.agent_message.input_text_blocks"]);
        Assert.Equal("1", record.Configuration["replay.agent_message.encrypted_content_blocks"]);
        Assert.Equal("1", record.Configuration["downstream.agent_message.count"]);
        Assert.Equal("1", record.Configuration["downstream.agent_message.encrypted_content_blocks"]);
        Assert.Contains("other:1", record.Configuration["downstream.input.types"]);
        var serialized = JsonSerializer.Serialize(record);
        Assert.DoesNotContain("PRIVATE_", serialized);
    }

    [Fact]
    public async Task Replay_rejection_does_not_echo_untrusted_parameter_or_item_type()
    {
        var (_, store, session, _) = Fixture("/v1/responses", 409, "application/json");
        const string request = """{"input":[{"type":"message"},{"type":"attacker-secret-type"}]}""";
        session.CaptureRequest(request, "downstream");
        session.CaptureReplayRejected(request, new LLMGateway.Providers.Protocols.ProtocolAdapterException(
            "bad code from caller", "private message", "input[1].type[secret]"));
        await session.SaveAsync();

        var record = Assert.Single(store.Records);
        Assert.Equal("unknown", record.Configuration["replay.reject.parameter"]);
        Assert.Equal("not_available", record.Configuration["replay.reject.input_type"]);
        var serialized = JsonSerializer.Serialize(record);
        Assert.DoesNotContain("attacker-secret-type", serialized);
        Assert.DoesNotContain("private message", serialized);
        Assert.DoesNotContain("secret", serialized);
    }

    [Theory]
    [InlineData("invalid_protocol_payload", 400)]
    [InlineData("invalid_native_input_item", 400)]
    [InlineData("opaque_agent_message_not_portable", 409)]
    public async Task Replay_rejection_preserves_status_and_counts_all_agent_messages(string code, int status)
    {
        var (_, store, session, _) = Fixture("/v1/responses", status, "application/json");
        const string request = """{"input":[{"type":"agent_message","content":[{"type":"input_text","text":"PRIVATE_TASK"}]},{"type":"agent_message","content":[{"type":"input_text","text":"PRIVATE_HEADER"},{"type":"encrypted_content","encrypted_content":"PRIVATE_CIPHER"}]},{"type":"PRIVATE_TYPE"}]}""";
        session.CaptureReplayRejected(request, new LLMGateway.Providers.Protocols.ProtocolAdapterException(code, "PRIVATE_ERROR", "input[2].type"));
        await session.SaveAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal(status, record.StatusCode);
        Assert.Equal("other", record.Configuration["replay.reject.input_type"]);
        Assert.Equal("2", record.Configuration["replay.agent_message.count"]);
        Assert.Equal("2", record.Configuration["replay.agent_message.input_text_blocks"]);
        Assert.Equal("1", record.Configuration["replay.agent_message.encrypted_content_blocks"]);
        Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(record));
    }

    [Fact]
    public async Task Error_after_a_large_success_frame_is_still_annotated()
    {
        var (ctx, store, session, output) = Fixture("/v1/responses", 200, "text/event-stream");
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        var success = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"" + new string('x', 300000) + "\"}\n\n";
        var failure = "event: error\ndata: {\"type\":\"error\",\"error\":{\"code\":\"failed\",\"message\":\"failed\"}}\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(success + failure));
        await stream.CompleteAsync();
        var text = Encoding.UTF8.GetString(output.ToArray());
        Assert.StartsWith(success, text);
        Assert.Contains(session.TraceId, text);
        Assert.Single(store.Records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mcp_tool_errors_keep_json_rpc_identity_and_include_the_code(bool streaming)
    {
        var (ctx, store, session, output) = Fixture("/mcp", 200, streaming ? "text/event-stream" : "application/json");
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        const string json = "{\"jsonrpc\":\"2.0\",\"id\":42,\"result\":{\"isError\":true,\"content\":[{\"type\":\"text\",\"text\":\"tool failed\"}]}}";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(streaming ? "event: message\ndata: " + json + "\n\n" : json));
        await stream.CompleteAsync();
        var text = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains(session.TraceId, text);
        Assert.Contains("\"id\":42", text);
        Assert.Contains("tool failed", text);
        Assert.Single(store.Records);
    }

    [Fact]
    public async Task Original_request_configuration_survives_adapter_and_parallel_candidate_work()
    {
        var (_, store, session, _) = Fixture("/v1/responses", 502, "application/json");
        session.CaptureRequest("{\"model\":\"public\",\"reasoning\":{\"effort\":\"high\"}}", "downstream");
        session.CaptureRequest("{\"model\":\"synthetic\",\"reasoning\":{\"effort\":\"low\"}}", "downstream");
        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() =>
        {
            var callback = session.BeginAttempt("ApiKey", "https://example.com/v1", "candidate-" + i, "Responses", "{\"model\":\"upstream\"}");
            callback!(400 + i, i, "candidate_failed", "trace-" + i);
        })));
        session.Fail(502, "all_candidates_failed");
        await session.SaveAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal("public", record.Configuration["downstream.model"]);
        Assert.Equal("high", record.Configuration["downstream.reasoning.effort"]);
        Assert.Equal(24, record.Attempts.Count);
        Assert.Equal(24, record.Attempts.Select(a => a.AttemptId).Distinct().Count());
        Assert.All(record.Attempts, attempt => Assert.NotNull(attempt.StatusCode));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compressed_error_bodies_are_bounded_and_rewritten_safely(bool corrupt)
    {
        var (ctx, store, session, output) = Fixture("/v1/responses", 500, "application/json");
        ctx.Response.Headers.ContentEncoding = "gzip";
        var original = Encoding.UTF8.GetBytes("{\"error\":{\"code\":\"upstream_failed\",\"message\":\"failed\"}}");
        using var compressed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionMode.Compress, true)) gzip.Write(original);
        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        await stream.WriteAsync(corrupt ? Encoding.UTF8.GetBytes("broken gzip") : compressed.ToArray());
        await stream.CompleteAsync();
        Assert.Contains(session.TraceId, Encoding.UTF8.GetString(output.ToArray()));
        Assert.False(ctx.Response.Headers.ContainsKey("Content-Encoding"));
        Assert.Single(store.Records);
    }

    internal static (DefaultHttpContext Context, MemoryStore Store, DiagnosticSession Session, MemoryStream Output) Fixture(string path, int status, string contentType)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = "POST";
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        var store = new MemoryStore();
        return (context, store, new DiagnosticSession(context, store), new MemoryStream());
    }

    internal sealed class MemoryStore : IDiagnosticStore
    {
        public List<DiagnosticRecord> Records { get; } = [];
        public bool FailWrites { get; set; }
        public Task<DiagnosticWriteResult> SaveAsync(DiagnosticRecord record, CancellationToken cancellationToken = default)
        { if (FailWrites) return Task.FromResult(new DiagnosticWriteResult(false, "failed")); Records.RemoveAll(r => r.TraceId == record.TraceId); Records.Add(record); return Task.FromResult(new DiagnosticWriteResult(true)); }
        public Task<DiagnosticRecord?> FindAsync(string traceId, CancellationToken cancellationToken = default) => Task.FromResult(Records.FirstOrDefault(r => r.TraceId == traceId));
        public Task<DiagnosticStoreStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DiagnosticStoreStatus(0, Records.Count));
        public Task CleanupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken cancellationToken = default) { Records.Clear(); return Task.CompletedTask; }
    }
}
