using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Providers.Protocols;

/// <summary>Streams translated frames without reading ahead of the downstream consumer.</summary>
internal sealed class GeminiChatResponseContent(HttpContent native, string model, bool includeUsage) : HttpContent
{
    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    public static HttpContent Create(HttpContent native, string model, bool includeUsage)
    {
        return new GeminiChatResponseContent(native, model, includeUsage)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
        };
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
    {
        var source = await native.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return new FrameStream(ReadFramesAsync(source, model, includeUsage).GetAsyncEnumerator(cancellationToken));
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        await using var frames = await CreateContentReadStreamAsync(cancellationToken).ConfigureAwait(false);
        await frames.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) native.Dispose();
        base.Dispose(disposing);
    }

    private static async IAsyncEnumerable<byte[]> ReadFramesAsync(Stream source, string model, bool includeUsage,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var started = new HashSet<int>();
        var finished = new HashSet<int>();
        JsonObject? usage = null;
        await foreach (var frame in ServerSentEvents.ReadAsync(source, cancellationToken).ConfigureAwait(false))
        {
            if (frame.IsDone) break;
            var root = JsonNode.Parse(frame.Data) as JsonObject
                ?? throw new ProtocolAdapterException("invalid_upstream_response", "Invalid Gemini streaming response.");
            if (root.ContainsKey("error"))
                throw new ProtocolAdapterException("invalid_upstream_response", "Gemini returned a streaming error.");
            usage = GeminiTextProtocolAdapter.ConvertUsage(root["usageMetadata"]) ?? usage;
            var choices = new JsonArray();
            if (root["candidates"] is JsonArray candidates)
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i] is not JsonObject candidate)
                        throw new ProtocolAdapterException("invalid_upstream_response", "Invalid Gemini streaming candidate.");
                    var index = candidate["index"] is JsonValue value && value.TryGetValue<int>(out var parsed) ? parsed : i;
                    if (finished.Contains(index)) continue;
                    var visible = GeminiTextProtocolAdapter.ReadVisibleText(candidate);
                    var reason = GeminiTextProtocolAdapter.FinishReason(GeminiTextProtocolAdapter.ReadString(candidate["finishReason"]));
                    if (visible.Length == 0 && reason is null) continue;
                    var delta = new JsonObject();
                    if (started.Add(index)) delta["role"] = "assistant";
                    if (visible.Length != 0) delta["content"] = visible;
                    choices.Add(new JsonObject { ["index"] = index, ["delta"] = delta, ["finish_reason"] = reason });
                    if (reason is not null) finished.Add(index);
                }
            }
            if (started.Count == 0 && root["promptFeedback"] is JsonObject feedback &&
                !string.IsNullOrWhiteSpace(GeminiTextProtocolAdapter.ReadString(feedback["blockReason"])))
            {
                started.Add(0);
                finished.Add(0);
                choices.Add(new JsonObject
                {
                    ["index"] = 0, ["delta"] = new JsonObject { ["role"] = "assistant" }, ["finish_reason"] = "content_filter"
                });
            }
            if (choices.Count > 0) yield return Encode(choices);
        }

        if (started.Count == 0 || !started.SetEquals(finished))
            throw new ProtocolAdapterException("invalid_upstream_response", "The Gemini stream ended before its final result.");
        if (includeUsage && usage is not null)
            yield return Encode(new JsonArray(), usage);
        yield return "data: [DONE]\n\n"u8.ToArray();

        byte[] Encode(JsonArray choices, JsonObject? totals = null)
        {
            var chunk = new JsonObject
            {
                ["id"] = id, ["created"] = created, ["object"] = "chat.completion.chunk", ["model"] = model, ["choices"] = choices
            };
            if (totals is not null) chunk["usage"] = totals;
            return Encoding.UTF8.GetBytes("data: " + chunk.ToJsonString() + "\n\n");
        }
    }

    private sealed class FrameStream(IAsyncEnumerator<byte[]> frames) : Stream
    {
        private byte[]? _current;
        private int _offset;
        private bool _finished;
        private bool _disposed;

        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_finished || buffer.IsEmpty) return 0;
            if (_current is null || _offset == _current.Length)
            {
                if (!await frames.MoveNextAsync().ConfigureAwait(false))
                {
                    _finished = true;
                    return 0;
                }
                _current = frames.Current;
                _offset = 0;
            }
            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                frames.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            base.Dispose(disposing);
        }
    }
}
