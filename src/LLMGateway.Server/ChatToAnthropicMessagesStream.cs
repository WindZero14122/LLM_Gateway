using System.Text;
using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

internal sealed class ChatToAnthropicMessagesStream(HttpContext downstream, string model) : Stream, IAsyncDisposable
{
    private readonly HttpContext _downstream = downstream;
    private readonly ChatCompletionsAnthropicMessagesStreamAdapter _adapter = new(model);
    private readonly SseFrameBuffer _frames = new();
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
    public override long Length => _frames.Length;
    public override long Position { get => _frames.Length; set => throw new NotSupportedException(); }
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
        _frames.Append(buffer.Span);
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
                await SseResponseWriter.WriteEventAsync(_writer, item, _log, cancellationToken).ConfigureAwait(false);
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
        while (_frames.TryTakeFrame(out var frame))
        {
            await ConvertFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        if (flushRemainder)
        {
            var remainder = _frames.DrainRemaining();
            if (remainder.Length > 0)
            {
                await ConvertFrameAsync(remainder, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ConvertFrameAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var frame = Encoding.UTF8.GetString(bytes.Span);
        var sse = SseFrameBuffer.TryParseEvent(frame, stripAllLeadingSpaces: true, includeId: false);
        if (sse is null) return;
        _sawDone |= sse.Data == "[DONE]";
        foreach (var item in _adapter.Convert(sse))
        {
            _downstream.Response.StatusCode = StatusCodes.Status200OK;
            _downstream.Response.ContentType = "text/event-stream";
            _downstream.Response.Headers.CacheControl = "no-cache";
            _writer ??= new StreamWriter(_downstream.Response.Body, new UTF8Encoding(false), leaveOpen: true);
            await SseResponseWriter.WriteEventAsync(_writer, item, _log, cancellationToken).ConfigureAwait(false);
            _hasOutput = true;
        }
    }

    private StreamWriter? _writer;
    private readonly StringBuilder _log = new();

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_writer is not null) await _writer.DisposeAsync().ConfigureAwait(false);
        _frames.Dispose();
        await _captured.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
