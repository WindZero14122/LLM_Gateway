using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO.Compression;
using LLMGateway.Core.Diagnostics;

namespace LLMGateway.Server.Diagnostics;

public sealed class DiagnosticMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-LLMGateway-Trace-Id";

    public async Task InvokeAsync(HttpContext context, GatewayRuntimeConfiguration runtime, IDiagnosticStore store)
    {
        if (LLMGateway.Server.BailianSpecial.BailianSpecialTextEndpoints.IsSpecialTextPath(context.Request.Path) ||
            LLMGateway.Server.Media.VendorNativeEndpoints.IsVendorNativePath(context.Request.Path) ||
            LLMGateway.Server.Media.Compatible.CompatibleMediaEndpoints.IsCompatibleMediaPath(context.Request.Path) ||
            context.Request.Path.StartsWithSegments(LLMGateway.Server.Media.Compatible.CompatibleVideoEndpoints.Route) ||
            context.Request.Path.StartsWithSegments(LLMGateway.Server.Media.BailianTranscriptionEndpoints.Route) ||
            context.Request.Path.StartsWithSegments(LLMGateway.Server.Media.BailianSynthesisEndpoints.Route) ||
            context.Request.Path.StartsWithSegments(LLMGateway.Server.Media.BailianImageGenerationEndpoints.Route) ||
            context.Request.Path.StartsWithSegments(LLMGateway.Server.Media.BailianVideoGenerationEndpoints.Route) ||
            !runtime.DiagnosticsEnabled || !(context.Request.Path.StartsWithSegments("/v1") || context.Request.Path.StartsWithSegments("/mcp")))
        { await next(context).ConfigureAwait(false); return; }
        var previous = DiagnosticExecution.Current;
        var session = new DiagnosticSession(context, store);
        DiagnosticExecution.Current = session;
        var original = context.Response.Body;
        await using var body = new DiagnosticResponseStream(original, context, session);
        context.Response.Body = body;
        context.Response.Headers[HeaderName] = session.TraceId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = session.TraceId;
            // Some adapters explicitly start a response before writing its error body.
            // The eventual annotation must not exceed an already committed upstream Content-Length.
            context.Response.ContentLength = null;
            return Task.CompletedTask;
        });
        session.Set("gateway.portable_context_enabled", runtime.PortableContextEnabled);
        session.Set("gateway.quota_protection_enabled", runtime.QuotaProtectionEnabled);
        session.Set("gateway.detailed_body_logging_enabled", runtime.DetailedRequestLoggingEnabled);
        try
        {
            await next(context).ConfigureAwait(false);
            await body.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        { session.Fail(499, "client_cancelled", "downstream_delivery"); }
        catch (Exception exception)
        {
            session.RecordException(exception);
            session.Fail(context.Response.HasStarted ? 502 : 500, "gateway_request_failed");
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 500;
                context.Response.ContentType = "application/json";
                await body.ResetAndWriteErrorAsync(context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                await body.TryWriteStreamFailureAsync(context.RequestAborted).ConfigureAwait(false);
            }
        }
        finally
        {
            if (context.Response.StatusCode >= 400) session.Fail(context.Response.StatusCode);
            if (session.SawStream && !session.SawTerminal && !session.Failed)
                session.Fail(context.RequestAborted.IsCancellationRequested ? 499 : 502, "stream_ended_without_terminal", "downstream_delivery");
            if (session.Failed)
            {
                await session.SaveAsync(refresh: true).ConfigureAwait(false);
            }
            context.Response.Body = original;
            DiagnosticExecution.Current = previous;
        }
    }
}

/// <summary>Buffers at most one SSE frame or one small JSON response. Successful frames remain byte-identical.</summary>
public sealed class DiagnosticResponseStream(Stream inner, HttpContext context, DiagnosticSession session) : Stream
{
    private const int Limit = 262144;
    private readonly MemoryStream _buffer = new();
    private bool _passthrough;
    private bool _completed;
    private bool _discardError;
    private bool _skippingLargeFrame;
    private int _skipNewlines;
    private bool IsSse => context.Response.StatusCode < 400 && context.Response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        if (_completed || _discardError) return;
        // The server does not normally send compressed downstream entities, but never corrupt one if an adapter does.
        if (context.Response.Headers.ContainsKey("Content-Encoding") && (context.Response.StatusCode < 400 || context.Response.HasStarted)) _passthrough = true;
        if (_passthrough)
        { await inner.WriteAsync(bytes, cancellationToken).ConfigureAwait(false); return; }
        if (!IsSse)
        {
            if (_buffer.Length + bytes.Length <= Limit) { await _buffer.WriteAsync(bytes, cancellationToken); return; }
            if (context.Response.StatusCode >= 400)
            {
                _buffer.SetLength(0);
                _discardError = true;
                session.Fail(context.Response.StatusCode, "upstream_error_body_too_large");
                return;
            }
            _passthrough = true;
            await inner.WriteAsync(_buffer.ToArray(), cancellationToken).ConfigureAwait(false);
            _buffer.SetLength(0);
            await inner.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return;
        }
        session.SawStream = true;
        if (!context.Response.HasStarted) ClearEntityHeaders();
        // Delimit on bytes: UTF-8 continuation bytes cannot be newline. CRLF and LF both work across writes.
        for (var index = 0; index < bytes.Length; index++)
        {
            if (_skippingLargeFrame)
            {
                // Resume inspection at the next frame, rather than disabling diagnostics for the rest of the stream.
                var start = index;
                for (; index < bytes.Length; index++)
                {
                    var value = bytes.Span[index];
                    if (value == 10) _skipNewlines++;
                    else if (value != 13) _skipNewlines = 0;
                    if (_skipNewlines >= 2) { _skippingLargeFrame = false; _skipNewlines = 0; break; }
                }
                var count = Math.Min(index + 1, bytes.Length) - start;
                await inner.WriteAsync(bytes.Slice(start, count), cancellationToken).ConfigureAwait(false);
                continue;
            }
            _buffer.WriteByte(bytes.Span[index]);
            var data = _buffer.GetBuffer();
            var length = (int)_buffer.Length;
            if (length >= 2 && data[length - 1] == 10 &&
                (data[length - 2] == 10 || (length >= 4 && data[length - 2] == 13 && data[length - 3] == 10 && data[length - 4] == 13)))
            {
                var output = await RewriteSseAsync(_buffer.ToArray()).ConfigureAwait(false);
                _buffer.SetLength(0);
                await inner.WriteAsync(output, cancellationToken).ConfigureAwait(false);
            }
            else if (length > Limit)
            {
                // Large payloads stay bounded. The response header still carries the code for this frame.
                await inner.WriteAsync(_buffer.ToArray(), cancellationToken).ConfigureAwait(false);
                _skipNewlines = data[length - 1] == 10 || (data[length - 1] == 13 && length > 1 && data[length - 2] == 10) ? 1 : 0;
                _buffer.SetLength(0);
                _skippingLargeFrame = true;
            }
        }
    }

    private async Task<byte[]> RewriteSseAsync(byte[] original)
    {
        var text = Encoding.UTF8.GetString(original);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var eventType = lines.FirstOrDefault(l => l.StartsWith("event:", StringComparison.Ordinal))?[6..].Trim();
        var data = string.Join("\n", lines.Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].TrimStart(' ')));
        if (data.Trim() == "[DONE]") { session.SawTerminal = true; return original; }
        JsonNode? node;
        try { node = JsonNode.Parse(data); }
        catch (JsonException) { return original; }
        if (node is not JsonObject obj) return original;
        var type = Text(obj["type"]) ?? eventType;
        var nested = obj["response"] as JsonObject;
        var status = Text(nested?["status"]);
        var error = obj["error"] ?? nested?["error"];
        var toolError = obj["result"] is JsonObject result && result["isError"]?.GetValueKind() == JsonValueKind.True;
        var isMcp = context.Request.Path.StartsWithSegments("/mcp");
        if (type is "response.completed" or "message_stop" ||
            obj["choices"] is JsonArray choices && choices.OfType<JsonObject>().Any(c => c["finish_reason"] is not null))
            session.SawTerminal = true;
        if (isMcp && (obj.ContainsKey("result") || obj.ContainsKey("error"))) session.SawTerminal = true;
        if (type is not ("error" or "response.failed" or "response.incomplete") &&
            status is not ("failed" or "incomplete" or "cancelled") && error is null && !toolError) return original;
        session.SawTerminal = true;
        session.Fail(502, ErrorCode((error as JsonObject)?["code"]) ?? type ?? "stream_error", "upstream_stream");
        await session.SaveAsync().ConfigureAwait(false);
        if (toolError && obj["result"] is JsonObject toolResult) AnnotateToolResult(toolResult);
        else Annotate(obj, error as JsonObject);
        var prefix = string.Join("\n", lines.Where(l => l.Length > 0 && !l.StartsWith("data:", StringComparison.Ordinal)));
        return Encoding.UTF8.GetBytes((prefix.Length > 0 ? prefix + "\n" : "") + "data: " + obj.ToJsonString() + "\n\n");
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static string? ErrorCode(JsonNode? node) => node?.GetValueKind() == JsonValueKind.Number ? node.ToJsonString() : Text(node);
    private string Suffix => $" [网关追溯码：{session.TraceId}{(session.Saved ? "" : "；诊断记录未保存")}]";
    private void Annotate(JsonObject root, JsonObject? error)
    {
        var target = error ?? root;
        var message = Text(target["message"]) ?? "The gateway could not complete this request.";
        target["message"] = message + Suffix;
    }

    private void AnnotateToolResult(JsonObject result)
    {
        var content = result["content"] as JsonArray ?? new JsonArray();
        if (result["content"] is null) result["content"] = content;
        content.Add(new JsonObject { ["type"] = "text", ["text"] = Suffix.Trim() });
    }

    private void ClearEntityHeaders()
    {
        if (context.Response.HasStarted) return;
        context.Response.ContentLength = null;
        context.Response.Headers.Remove("ETag");
        context.Response.Headers.Remove("Content-MD5");
    }

    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed) return;
        if (IsSse)
        {
            if (_buffer.Length > 0) { await inner.WriteAsync(_buffer.ToArray(), cancellationToken); _buffer.SetLength(0); }
            if (!session.SawTerminal && !session.Failed && !_passthrough)
            {
                session.Fail(502, "stream_ended_without_terminal", "upstream_stream");
                await TryWriteStreamFailureAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else if (!_passthrough)
        {
            var original = _buffer.ToArray();
            if (context.Response.StatusCode >= 400 && context.Response.Headers.TryGetValue("Content-Encoding", out var encoding))
            {
                original = DecodeError(original, encoding.ToString());
                context.Response.Headers.Remove("Content-Encoding");
            }
            JsonObject? root = null;
            try { root = JsonNode.Parse(original) as JsonObject; } catch (JsonException) { }
            var nested = root?["response"] as JsonObject;
            var error = root?["error"] ?? nested?["error"];
            var status = Text(root?["status"]) ?? Text(nested?["status"]);
            var mcpError = root?["result"] is JsonObject result && result["isError"]?.GetValueKind() == JsonValueKind.True;
            if (context.Response.StatusCode >= 400 || error is not null || status is "failed" or "incomplete" || mcpError || _discardError)
            {
                session.Fail(context.Response.StatusCode >= 400 ? context.Response.StatusCode : 502, ErrorCode((error as JsonObject)?["code"]) ?? "upstream_error");
                await session.SaveAsync().ConfigureAwait(false);
                if (root is null)
                {
                    root = context.Request.Path.StartsWithSegments("/mcp")
                        ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = new JsonObject { ["code"] = -32603, ["message"] = "The upstream request failed." } }
                        : new JsonObject { ["error"] = new JsonObject { ["type"] = "upstream_error", ["code"] = "upstream_error", ["message"] = "The upstream request failed." } };
                    if (context.Request.Path.StartsWithSegments("/v1/messages")) root["type"] = "error";
                    context.Response.ContentType = "application/json";
                    context.Response.Headers.Remove("Content-Encoding");
                }
                if (mcpError && root["result"] is JsonObject toolResult) AnnotateToolResult(toolResult);
                else Annotate(root, (root["error"] ?? (root["response"] as JsonObject)?["error"]) as JsonObject);
                ClearEntityHeaders();
                await inner.WriteAsync(Encoding.UTF8.GetBytes(root.ToJsonString()), cancellationToken).ConfigureAwait(false);
            }
            else if (original.Length > 0) await inner.WriteAsync(original, cancellationToken).ConfigureAwait(false);
        }
        _completed = true;
        await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ResetAndWriteErrorAsync(CancellationToken cancellationToken)
    {
        _buffer.SetLength(0);
        _passthrough = false;
        _discardError = false;
        var error = new JsonObject { ["message"] = "The gateway request could not be completed.", ["type"] = "api_error", ["code"] = "gateway_request_failed" };
        var root = new JsonObject { ["error"] = error };
        if (context.Request.Path.StartsWithSegments("/mcp"))
        { root["jsonrpc"] = "2.0"; root["id"] = null; error["code"] = -32603; error.Remove("type"); }
        else if (context.Request.Path.Value?.EndsWith("/messages", StringComparison.Ordinal) == true) root["type"] = "error";
        await WriteAsync(Encoding.UTF8.GetBytes(root.ToJsonString()), cancellationToken);
        await CompleteAsync(cancellationToken);
    }

    private static byte[] DecodeError(byte[] bytes, string encoding)
    {
        try
        {
            using var source = new MemoryStream(bytes, writable: false);
            using Stream decoder = encoding.ToLowerInvariant() switch
            {
                "gzip" => new GZipStream(source, CompressionMode.Decompress),
                "br" => new BrotliStream(source, CompressionMode.Decompress),
                "deflate" => new DeflateStream(source, CompressionMode.Decompress),
                "identity" => source,
                _ => Stream.Null
            };
            using var output = new MemoryStream();
            var block = new byte[8192];
            int count;
            while ((count = decoder.Read(block)) > 0)
            {
                if (output.Length + count > Limit) return [];
                output.Write(block, 0, count);
            }
            return output.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return []; }
    }

    public async Task TryWriteStreamFailureAsync(CancellationToken cancellationToken)
    {
        if (!IsSse || session.SawTerminal || cancellationToken.IsCancellationRequested) return;
        session.SawTerminal = true;
        await session.SaveAsync().ConfigureAwait(false);
        var details = new JsonObject { ["type"] = "api_error", ["code"] = "upstream_stream_failed", ["message"] = "The upstream stream ended unexpectedly." + Suffix };
        var error = new JsonObject { ["type"] = "error", ["error"] = details };
        var eventPrefix = "event: error\n";
        if (context.Request.Path.StartsWithSegments("/v1/chat/completions"))
        { error.Remove("type"); eventPrefix = ""; }
        else if (context.Request.Path.StartsWithSegments("/v1/responses"))
        { error.Remove("error"); error["code"] = "upstream_stream_failed"; error["message"] = details["message"]!.DeepClone(); error["param"] = null; }
        try
        {
            await inner.WriteAsync(Encoding.UTF8.GetBytes(eventPrefix + "data: " + error.ToJsonString() + "\n\n"), cancellationToken).ConfigureAwait(false);
            await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    public override void Flush() { if (IsSse || _passthrough) inner.Flush(); }
    public override Task FlushAsync(CancellationToken cancellationToken)
        => IsSse || _passthrough ? inner.FlushAsync(cancellationToken) : Task.CompletedTask;
    protected override void Dispose(bool disposing) { if (disposing) _buffer.Dispose(); base.Dispose(disposing); }
}
