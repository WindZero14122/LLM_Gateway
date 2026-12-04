using System.Text;
using System.Text.Json;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server.Compatibility;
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
        Assert.DoesNotContain("upstream-trace", text);
        Assert.Contains(DiagnosticMetadata.Identifier("upstream-trace"), text);
        Assert.Contains("high", text);
        Assert.Contains("0.8", text);
    }

    [Fact]
    public async Task Diagnostic_failure_projects_only_known_fields_and_never_saves_freeform_metadata()
    {
        var (ctx, store, session, output) = Fixture("/v1/responses", 502, "application/json");
        ctx.TraceIdentifier = "TRACE_SECRET123";
        ctx.Request.Method = "SECRET_METHOD999";
        session.Set("workbuddy.upstream_request_id", "ID_SECRET123");
        session.Set("race.member.ROUTEKEY_SECRET123", "VALUE_SECRET123");
        session.Set("FREEFORM_SECRET123", new FormatterThatMustNotRun());
        session.CaptureRequest("""
            {"model":"MODEL_SECRET123","temperature":"TEMPERATURE_SECRET123",
             "reasoning":{"effort":"EFFORT_SECRET123","summary":"SUMMARY_SECRET123"},
             "tools":[{"name":"TOOL_SECRET123","arguments":{"authorization":"BEARER_SECRET123"}}],"stream":true}
            """, "downstream");
        var completion = session.BeginAttempt("KIND_SECRET123", "https://HOST_SECRET123.example/api/PATH_SECRET123",
            "UPSTREAM_SECRET123", "PROTOCOL_SECRET123", "{}");
        completion!(502, 42, "REASON_SECRET123", "CORRELATION_SECRET123");

        await using var stream = new DiagnosticResponseStream(output, ctx, session);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(
            """{"error":{"code":"CODE_SECRET123","message":"BODY_SECRET123"}}"""));
        await stream.CompleteAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal("upstream_error", record.ErrorCode);
        Assert.Equal("other", record.Method);
        Assert.Equal("True", record.Configuration["downstream.stream"]);
        Assert.Equal("unrecognized", record.Configuration["downstream.reasoning.effort"]);
        Assert.DoesNotContain("SECRET123", JsonSerializer.Serialize(record));
        // Persistence rules do not change the configured API response protocol.
        Assert.Contains("CODE_SECRET123", Encoding.UTF8.GetString(output.ToArray()));
    }

    private sealed class FormatterThatMustNotRun
    {
        public override string ToString() => throw new InvalidOperationException("This must not be formatted.");
    }

    [Fact]
    public async Task Browser_tabs_replay_rejection_diagnostic_omits_context_content()
    {
        const string privateContent = "PRIVATE_BROWSER_TITLE https://private.example.invalid/path";
        var requestJson = $$"""{"input":[{"type":"function_call_output","id":"fco_tabs","name":"browser_tabs","namespace":"agent","output":{{JsonSerializer.Serialize(privateContent)}}},{"type":"function_call_output","output":"malformed"}]}""";
        var error = Assert.Throws<ProtocolAdapterException>(() => AlibabaTokenPlanResponsesRequestPolicy.Normalize(requestJson));
        var (_, store, session, _) = Fixture("/v1/responses", 400, "application/json");
        session.CaptureReplayRejected(requestJson, error);
        session.Fail(400, error.Code);
        Assert.True(await session.SaveAsync());

        var record = Assert.Single(store.Records);
        var serialized = JsonSerializer.Serialize(record);
        Assert.Equal("input[1].call_id", record.Configuration["replay.reject.parameter"]);
        Assert.Equal("function_call_output", record.Configuration["replay.reject.input_type"]);
        Assert.DoesNotContain(privateContent, serialized);
        Assert.DoesNotContain("private.example.invalid", serialized);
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
        Assert.Equal(DiagnosticMetadata.Identifier("public"), record.Configuration["downstream.model"]);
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
