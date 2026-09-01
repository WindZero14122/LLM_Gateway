using System.Text;

namespace LLMGateway.Server;

internal static class UpstreamResponseReader
{
    internal const long MaxResponseBodyBytes = 20 * 1024 * 1024;

    internal static async Task<string> ReadUtf8StringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        EnsureContentLength(content);

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limitedStream = new ResponseSizeLimitStream(stream, MaxResponseBodyBytes);
        using var reader = new StreamReader(
            limitedStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
            detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task CopyToAsync(HttpContent content, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(destination);
        EnsureContentLength(content);

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var limitedStream = new ResponseSizeLimitStream(stream, MaxResponseBodyBytes);
        await limitedStream.CopyToAsync(destination, 64 * 1024, cancellationToken).ConfigureAwait(false);
    }

    internal static Stream Limit(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new ResponseSizeLimitStream(stream, MaxResponseBodyBytes);
    }

    private static void EnsureContentLength(HttpContent content)
    {
        if (content.Headers.ContentLength is > MaxResponseBodyBytes)
        {
            throw new UpstreamResponseTooLargeException();
        }
    }

    private sealed class ResponseSizeLimitStream(Stream inner, long maximumBytes) : Stream
    {
        private readonly Stream _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        private readonly long _maximumBytes = maximumBytes > 0 ? maximumBytes : throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        private long _bytesRead;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _bytesRead;
        public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return ReadCore(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
            => ReadCore(buffer);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var allowed = await PrepareReadAsync(buffer.Length, cancellationToken).ConfigureAwait(false);
            if (allowed == 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            _bytesRead += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int ReadCore(Span<byte> buffer)
        {
            var allowed = PrepareRead(buffer.Length);
            if (allowed == 0)
            {
                return 0;
            }

            var read = _inner.Read(buffer[..allowed]);
            _bytesRead += read;
            return read;
        }

        private int PrepareRead(int requested)
        {
            if (requested == 0)
            {
                return 0;
            }

            if (_bytesRead < _maximumBytes)
            {
                return (int)Math.Min(requested, _maximumBytes - _bytesRead);
            }

            Span<byte> probe = stackalloc byte[1];
            if (_inner.Read(probe) > 0)
            {
                throw new UpstreamResponseTooLargeException();
            }

            return 0;
        }

        private async ValueTask<int> PrepareReadAsync(int requested, CancellationToken cancellationToken)
        {
            if (requested == 0)
            {
                return 0;
            }

            if (_bytesRead < _maximumBytes)
            {
                return (int)Math.Min(requested, _maximumBytes - _bytesRead);
            }

            var probe = new byte[1];
            if (await _inner.ReadAsync(probe.AsMemory(), cancellationToken).ConfigureAwait(false) > 0)
            {
                throw new UpstreamResponseTooLargeException();
            }

            return 0;
        }
    }
}

internal sealed class UpstreamResponseTooLargeException : Exception
{
    public UpstreamResponseTooLargeException()
        : base("The upstream response exceeds the gateway limit.")
    {
    }
}
