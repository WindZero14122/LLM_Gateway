using System.Text;
using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

internal sealed class ChatToAnthropicMessagesStream(HttpContext downstream, string model) : Stream, IAsyncDisposable
{
    private readonly HttpContext _downstream = downstream;
    private readonly ChatCompletionsAnthropicMessagesStreamAdapter _adapter = new(model);
    private readonly MemoryStream _pending = new();
    private readonly MemoryStream _captured = new();
    private bool _sawDone;
    private bool _hasOutput;
    private bool _disposed;

    public bool HasOutput => _hasOutput;
    public bool HasTerminal => _sawDone || (_adapter.Completed && !_adapter.HasError);
    public byte[] CapturedBytes => _captured.ToArray();
    public bool HasError => _adapter.HasError;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _pending.Length;
    public override long Position { get => _pending.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ChatToAnthropicMessagesStream));
        if (_captured.Length + buffer.Length > UpstreamResponseReader.MaxResponseBodyBytes)
            throw new UpstreamResponseTooLargeException();
        _captured.Write(buffer.Span);
        _pending.Position = _pending.Length;
        _pending.Write(buffer.Span);
        await ProcessFramesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        await ProcessFramesAsync(cancellationToken, flushRemainder: true).ConfigureAwait(false);
        if (!_sawDone && !_adapter.HasError && _adapter.HasPendingFinishReason)
        {
            foreach (var item in _adapter.Complete())
            {
                _downstream.Response.StatusCode = StatusCodes.Status200OK;
                _downstream.Response.ContentType = "text/event-stream";
                _downstream.Response.Headers.CacheControl = "no-cache";
                _writer ??= new StreamWriter(_downstream.Response.Body, new UTF8Encoding(false), leaveOpen: true);
                await AnthropicMessagesProxy.WriteSseAsync(_writer, item, _log, cancellationToken).ConfigureAwait(false);
                _hasOutput = true;
            }
        }
        if (HasTerminal || _adapter.HasError) return;
        if (_hasOutput)
        {
            _downstream.Abort();
            throw new IOException("The converted Anthropic Messages stream ended after output without a valid terminal event.");
        }
    }

    private async Task ProcessFramesAsync(CancellationToken cancellationToken, bool flushRemainder = false)
    {
        var bytes = _pending.ToArray();
        var consumed = 0;
        for (var i = 0; i + 1 < bytes.Length; i++)
        {
            var end = bytes[i] == (byte)'\n' && bytes[i + 1] == (byte)'\n' ? i + 2
                : i + 3 < bytes.Length && bytes[i] == (byte)'\r' && bytes[i + 1] == (byte)'\n' && bytes[i + 2] == (byte)'\r' && bytes[i + 3] == (byte)'\n' ? i + 4
                : -1;
            if (end < 0) continue;
            await ConvertFrameAsync(bytes.AsMemory(consumed, end - consumed), cancellationToken).ConfigureAwait(false);
            consumed = end;
            i = end - 1;
        }
        if (flushRemainder && consumed < bytes.Length)
            await ConvertFrameAsync(bytes.AsMemory(consumed), cancellationToken).ConfigureAwait(false);
        if (consumed > 0 || flushRemainder) ReplacePending(bytes.AsSpan(flushRemainder ? bytes.Length : consumed));
    }

    private async Task ConvertFrameAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var frame = Encoding.UTF8.GetString(bytes.Span);
        string? eventName = null;
        var data = new StringBuilder();
        foreach (var line in frame.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("event:", StringComparison.Ordinal)) eventName = line[6..].TrimStart();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line[5..].TrimStart());
            }
        }
        if (data.Length == 0) return;
        var payload = data.ToString();
        var isDone = payload == "[DONE]";
        _sawDone |= isDone;
        var sse = new ServerSentEvent(payload, eventName);
        foreach (var item in _adapter.Convert(sse))
        {
            _downstream.Response.StatusCode = StatusCodes.Status200OK;
            _downstream.Response.ContentType = "text/event-stream";
            _downstream.Response.Headers.CacheControl = "no-cache";
            _writer ??= new StreamWriter(_downstream.Response.Body, new UTF8Encoding(false), leaveOpen: true);
            await AnthropicMessagesProxy.WriteSseAsync(_writer, item, _log, cancellationToken).ConfigureAwait(false);
            _hasOutput = true;
        }
    }

    private void ReplacePending(ReadOnlySpan<byte> remaining)
    {
        _pending.SetLength(0);
        _pending.Position = 0;
        _pending.Write(remaining);
        _pending.Position = _pending.Length;
    }

    private StreamWriter? _writer;
    private readonly StringBuilder _log = new();

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_writer is not null) await _writer.DisposeAsync().ConfigureAwait(false);
        await _pending.DisposeAsync().ConfigureAwait(false);
        await _captured.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
