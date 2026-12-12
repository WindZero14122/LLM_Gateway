using System.Buffers;
using System.IO.Compression;
using System.Text;

namespace LLMGateway.Server;

/// <summary>
/// Reads a request body while enforcing a byte limit even when the request is
/// sent with chunked transfer encoding (and therefore has no Content-Length).
/// A gzip or zstd Content-Encoding is decompressed, because a local Codex
/// client compresses its OpenAI-provider requests; the same limit is enforced
/// again on the decompressed bytes so a compressed body cannot expand without
/// bound.
/// </summary>
internal static class RequestBodyReader
{
    private const int MaxReservationBytes = 2 * 1024 * 1024;

    public static async Task<string> ReadUtf8Async(
        HttpRequest request,
        long maxBytes,
        CancellationToken cancellationToken = default)
        => Encoding.UTF8.GetString((await ReadUtf8PayloadAsync(request, maxBytes, cancellationToken).ConfigureAwait(false)).Span);

    public static async Task<ReadOnlyMemory<byte>> ReadUtf8PayloadAsync(
        HttpRequest request,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        string? contentEncoding = request.Headers.ContentEncoding.ToString().Trim();
        if (contentEncoding.Length == 0)
        {
            contentEncoding = null;
        }
        var isChunked = IsChunked(request);

        var declaredLength = request.ContentLength;
        if (declaredLength is { } contentLength && contentLength > maxBytes)
        {
            throw new RequestBodyTooLargeException(
                maxBytes,
                contentLength,
                RequestBodyTooLargeFailurePhase.ContentLength,
                contentEncoding,
                isChunked);
        }

        var decompressor = ResolveDecompression(request);
        var capacityHint = !isChunked && decompressor is null && declaredLength is > 0 and <= MaxReservationBytes
            ? (int)declaredLength.Value
            : 0;

        await using var encoded = new RequestBodyLimitStream(request.Body, maxBytes, contentEncoding, isChunked);
        await using var content = decompressor is null
            ? encoded
            : decompressor(encoded);

        await using var normalized = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long total = 0;
        try
        {
            while (true)
            {
                var read = await content.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (decompressor is not null && total > maxBytes)
                {
                    await DrainEncodedBodyAsync(encoded, buffer, cancellationToken).ConfigureAwait(false);
                    throw new RequestBodyTooLargeException(
                        maxBytes,
                        total,
                        RequestBodyTooLargeFailurePhase.DecompressedBody,
                        contentEncoding,
                        isChunked);
                }

                // Only reserve on growth once at least half the declared bytes have arrived.
                // The header is a hint, never the read limit or evidence of a complete body.
                if (total <= capacityHint && total * 2 >= capacityHint && total > normalized.Capacity)
                {
                    normalized.Capacity = capacityHint;
                }

                await normalized.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            if (decompressor is not null)
            {
                await DrainEncodedBodyAsync(encoded, buffer, cancellationToken).ConfigureAwait(false);
            }

            return await NormalizeToUtf8Async(normalized, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (decompressor is not null &&
            (exception is InvalidDataException or ZstdSharp.ZstdException))
        {
            // Preserve the wire-size error if decoding failed before the end of an oversized request.
            await DrainEncodedBodyAsync(encoded, buffer, cancellationToken).ConfigureAwait(false);
            throw new DecoderFallbackException("The compressed request body could not be decompressed.", exception);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<ReadOnlyMemory<byte>> NormalizeToUtf8Async(MemoryStream buffer, CancellationToken cancellationToken)
    {
        var bytes = buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
        if (HasUtf16OrUtf32Bom(bytes.Span))
        {
            buffer.Position = 0;
            using var reader = new StreamReader(buffer,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            return Encoding.UTF8.GetBytes(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
        }

        if (bytes.Length >= 3 && bytes.Span[0] == 0xEF && bytes.Span[1] == 0xBB && bytes.Span[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetCharCount(bytes.Span);
        return bytes;
    }

    private static async Task DrainEncodedBodyAsync(Stream encoded, byte[] buffer, CancellationToken cancellationToken)
    {
        while (await encoded.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) != 0)
        {
        }
    }

    private static bool HasUtf16OrUtf32Bom(ReadOnlySpan<byte> bytes)
        => (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00) ||
           (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF) ||
           (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) ||
           (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF);

    private static Func<Stream, Stream>? ResolveDecompression(HttpRequest request)
    {
        var encoding = request.Headers.ContentEncoding.ToString();
        if (string.IsNullOrWhiteSpace(encoding) || encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // A local Codex client compresses its OpenAI-provider requests, and it
        // uses zstd, which the BCL does not ship yet; ZstdSharp.Port is the pure
        // managed codec, so a self-contained publish needs no native library.
        if (encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase))
        {
            return static source => new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        }

        if (encoding.Equals("zstd", StringComparison.OrdinalIgnoreCase))
        {
            // The codec's input-buffer size is independent of the gateway's body limits.
            return static source => new ZstdSharp.DecompressionStream(source, leaveOpen: true);
        }

        throw new UnsupportedRequestBodyEncodingException(encoding);
    }

    private sealed class RequestBodyLimitStream(
        Stream inner,
        long maximumBytes,
        string? contentEncoding,
        bool isChunked) : Stream
    {
        private long _totalBytes;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
            => CheckRead(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer)
            => CheckRead(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => CheckRead(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => CheckRead(await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false));

        private int CheckRead(int read)
        {
            if (read == 0) return 0;
            _totalBytes += read;
            if (_totalBytes > maximumBytes)
            {
                throw new RequestBodyTooLargeException(
                    maximumBytes,
                    _totalBytes,
                    RequestBodyTooLargeFailurePhase.RequestBody,
                    contentEncoding,
                    isChunked);
            }

            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static bool IsChunked(HttpRequest request)
        => request.Headers.TransferEncoding
            .ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(value => value.Equals("chunked", StringComparison.OrdinalIgnoreCase));
}

/// <summary>The request declares a Content-Encoding the gateway cannot decode.</summary>
internal sealed class UnsupportedRequestBodyEncodingException(string encoding)
    : Exception($"The request Content-Encoding '{encoding}' is not supported.");

internal static class RequestBodyTooLargeFailurePhase
{
    public const string ContentLength = "content_length";
    public const string RequestBody = "request_body";
    public const string DecompressedBody = "decompressed_body";
    public const string SerializedBody = "serialized_body";
}

internal sealed class RequestBodyTooLargeException : Exception
{
    public RequestBodyTooLargeException(long maxBytes)
        : this(maxBytes, FirstByteBeyond(maxBytes), RequestBodyTooLargeFailurePhase.SerializedBody)
    {
    }

    public RequestBodyTooLargeException(
        long maxBytes,
        long observedBytesLowerBound,
        string failurePhase,
        string? contentEncoding = null,
        bool? isChunked = null)
        : base($"The request body exceeds the {maxBytes} byte limit.")
    {
        MaxBytes = maxBytes;
        ObservedBytesLowerBound = observedBytesLowerBound;
        FailurePhase = failurePhase;
        ContentEncoding = contentEncoding;
        IsChunked = isChunked;
    }

    public long MaxBytes { get; }
    public long ObservedBytesLowerBound { get; }
    public string FailurePhase { get; }
    public string? ContentEncoding { get; }
    public bool? IsChunked { get; }

    private static long FirstByteBeyond(long maxBytes)
        => maxBytes == long.MaxValue ? long.MaxValue : maxBytes + 1;
}
