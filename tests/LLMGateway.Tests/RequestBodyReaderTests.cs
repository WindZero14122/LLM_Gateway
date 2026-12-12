using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;
using ZstdSharp;

namespace LLMGateway.Tests;

/// <summary>
/// A local Codex client compresses its OpenAI-provider request bodies with
/// zstd; the gateway has to decode them before any protocol work happens.
/// </summary>
public sealed class RequestBodyReaderTests
{
    private const string Payload = "{\"model\":\"m\",\"input\":\"hello\"}";

    [Theory]
    [InlineData(64 * 1024 + 100, null)]
    [InlineData(1024 * 1024 + 100, "identity")]
    [InlineData(2 * 1024 * 1024, null)]
    public async Task Known_plain_body_keeps_only_the_declared_capacity(int length, string? encoding)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)'a');
        var payload = await RequestBodyReader.ReadUtf8PayloadAsync(CreateRequest(bytes, encoding), length);

        Assert.True(payload.Span.SequenceEqual(bytes));
        Assert.True(MemoryMarshal.TryGetArray(payload, out var segment));
        Assert.Equal(length, segment.Array!.Length);
    }

    [Theory]
    [InlineData(0, 2 * 1024 * 1024)]
    [InlineData(1, 2 * 1024 * 1024)]
    [InlineData(65536, 131073)]
    [InlineData(1024 * 1024 + 1, 2 * 1024 * 1024 + 1)]
    public async Task Reservation_requires_half_the_bytes_and_a_bounded_hint(int received, int declared)
    {
        var bytes = new byte[received];
        var payload = await RequestBodyReader.ReadUtf8PayloadAsync(
            CreateRequest(bytes, null, declared), declared);

        Assert.Equal(received, payload.Length);
        Assert.True(MemoryMarshal.TryGetArray(payload, out var segment));
        Assert.True(segment.Array!.Length < declared);
    }

    [Fact]
    public async Task Understated_length_neither_truncates_nor_bypasses_the_wire_limit()
    {
        var bytes = new byte[65537];
        bytes[^1] = (byte)'z';
        var payload = await RequestBodyReader.ReadUtf8PayloadAsync(CreateRequest(bytes, null, 1), bytes.Length);
        Assert.True(payload.Span.SequenceEqual(bytes));

        var error = await Assert.ThrowsAsync<RequestBodyTooLargeException>(() =>
            RequestBodyReader.ReadUtf8PayloadAsync(CreateRequest(bytes, null, 1), bytes.Length - 1));
        Assert.Equal(RequestBodyTooLargeFailurePhase.RequestBody, error.FailurePhase);
        Assert.Equal(bytes.Length, error.ObservedBytesLowerBound);
    }

    [Fact]
    public async Task Unknown_length_and_chunked_reads_ignore_capacity_hints()
    {
        var bytes = new byte[65536];
        var unknown = CreateRequest(bytes, null);
        unknown.ContentLength = null;
        var chunked = CreateRequest(bytes, null, 100000, chunked: true);
        foreach (var request in new[] { unknown, chunked })
        {
            var payload = await RequestBodyReader.ReadUtf8PayloadAsync(request, 100000);
            Assert.True(payload.Span.SequenceEqual(bytes));
            Assert.True(MemoryMarshal.TryGetArray(payload, out var segment));
            Assert.True(segment.Array!.Length < 100000);
        }
    }

    [Fact]
    public async Task Known_length_does_not_skip_utf8_validation_or_cancellation()
    {
        await Assert.ThrowsAsync<DecoderFallbackException>(() =>
            RequestBodyReader.ReadUtf8PayloadAsync(CreateRequest([0xff], null), 1024));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RequestBodyReader.ReadUtf8PayloadAsync(CreateRequest([1], null), 1024, new CancellationToken(true)));
    }

    [Fact]
    public async Task Reads_an_uncompressed_body()
    {
        var request = CreateRequest(Encoding.UTF8.GetBytes(Payload), contentEncoding: null);

        Assert.Equal(Payload, await RequestBodyReader.ReadUtf8Async(request, 1024));
    }

    [Fact]
    public async Task Utf8_payload_reader_preserves_plain_payload_bytes_without_a_string_round_trip()
    {
        var payload = Encoding.UTF8.GetBytes("{\"messages\":[{\"content\":\"你好🌱\"}]}");
        var request = CreateRequest(payload, contentEncoding: null);

        var actual = await RequestBodyReader.ReadUtf8PayloadAsync(request, 1024);

        Assert.Equal(payload, actual.ToArray());
    }

    [Fact]
    public async Task Utf8_payload_reader_transcodes_a_bom_marked_utf16_body()
    {
        var encoding = Encoding.Unicode;
        var payload = encoding.GetPreamble().Concat(encoding.GetBytes(Payload)).ToArray();
        var request = CreateRequest(payload, contentEncoding: null);

        var actual = await RequestBodyReader.ReadUtf8PayloadAsync(request, 1024);

        Assert.Equal(Encoding.UTF8.GetBytes(Payload), actual.ToArray());
    }

    [Fact]
    public async Task Reads_a_zstd_compressed_body()
    {
        var request = CreateRequest(CompressZstd(Encoding.UTF8.GetBytes(Payload)), "zstd");

        Assert.Equal(Payload, await RequestBodyReader.ReadUtf8Async(request, 1024));
    }

    [Fact]
    public async Task Reads_a_gzip_compressed_body()
    {
        var request = CreateRequest(CompressGzip(Encoding.UTF8.GetBytes(Payload)), "gzip");

        Assert.Equal(Payload, await RequestBodyReader.ReadUtf8Async(request, 1024));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("zstd")]
    public async Task Reads_a_large_compressed_body_without_changing_the_payload(string encoding)
    {
        var value = "{\"model\":\"m\",\"input\":\"" + new string('x', 2 * 1024 * 1024) + "\"}";
        var bytes = Encoding.UTF8.GetBytes(value);
        var compressed = encoding == "gzip" ? CompressGzip(bytes) : CompressZstd(bytes);
        var request = CreateRequest(compressed, encoding, chunked: true);
        using var body = new AsyncOnlyRequestBody(compressed);
        request.Body = body;

        var actual = await RequestBodyReader.ReadUtf8PayloadAsync(request, bytes.Length + 1L);

        Assert.Equal(bytes, actual.ToArray());
        Assert.InRange(body.LargestReadSize, 1, 256 * 1024);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("zstd")]
    public async Task Enforces_the_wire_limit_on_a_chunked_compressed_body(string encoding)
    {
        var uncompressed = new byte[16 * 1024];
        new Random(1234).NextBytes(uncompressed);
        var compressed = encoding == "gzip" ? CompressGzip(uncompressed) : CompressZstd(uncompressed);
        Assert.True(compressed.Length > 4096);
        var request = CreateRequest(compressed, encoding, contentLength: null, chunked: true);

        var exception = await Assert.ThrowsAsync<RequestBodyTooLargeException>(
            () => RequestBodyReader.ReadUtf8PayloadAsync(request, 4096));

        Assert.Equal(RequestBodyTooLargeFailurePhase.RequestBody, exception.FailurePhase);
        Assert.Equal(encoding, exception.ContentEncoding);
        Assert.True(exception.IsChunked);
        Assert.True(exception.ObservedBytesLowerBound > exception.MaxBytes);
    }

    [Fact]
    public async Task Treats_the_identity_encoding_as_plain_text()
    {
        var request = CreateRequest(Encoding.UTF8.GetBytes(Payload), "identity");

        Assert.Equal(Payload, await RequestBodyReader.ReadUtf8Async(request, 1024));
    }

    [Fact]
    public async Task Refuses_an_unsupported_content_encoding()
    {
        var request = CreateRequest(Encoding.UTF8.GetBytes(Payload), "br");

        var exception = await Assert.ThrowsAsync<UnsupportedRequestBodyEncodingException>(
            () => RequestBodyReader.ReadUtf8Async(request, 1024));

        Assert.Contains("br", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enforces_the_limit_on_the_decompressed_size()
    {
        // Highly compressible input: the compressed body is tiny, so only the
        // decompressed bound can reject it.
        var request = CreateRequest(CompressZstd(Encoding.UTF8.GetBytes(new string('a', 64 * 1024))), "zstd");

        var exception = await Assert.ThrowsAsync<RequestBodyTooLargeException>(
            () => RequestBodyReader.ReadUtf8Async(request, 4096));

        Assert.Equal(RequestBodyTooLargeFailurePhase.DecompressedBody, exception.FailurePhase);
        Assert.Equal("zstd", exception.ContentEncoding);
        Assert.False(exception.IsChunked);
        Assert.True(exception.ObservedBytesLowerBound > exception.MaxBytes);
    }

    [Fact]
    public async Task Reports_a_declared_content_length_without_reading_the_body()
    {
        var request = CreateRequest([], contentEncoding: null, contentLength: 4097);

        var exception = await Assert.ThrowsAsync<RequestBodyTooLargeException>(
            () => RequestBodyReader.ReadUtf8Async(request, 4096));

        Assert.Equal(RequestBodyTooLargeFailurePhase.ContentLength, exception.FailurePhase);
        Assert.Equal(4097, exception.ObservedBytesLowerBound);
        Assert.False(exception.IsChunked);
    }

    [Fact]
    public async Task Reports_a_chunked_request_body_phase()
    {
        var request = CreateRequest(new byte[8192], contentEncoding: null, contentLength: null, chunked: true);

        var exception = await Assert.ThrowsAsync<RequestBodyTooLargeException>(
            () => RequestBodyReader.ReadUtf8Async(request, 4096));

        Assert.Equal(RequestBodyTooLargeFailurePhase.RequestBody, exception.FailurePhase);
        Assert.True(exception.IsChunked);
        Assert.True(exception.ObservedBytesLowerBound > exception.MaxBytes);
    }

    [Fact]
    public async Task Refuses_a_body_that_is_not_valid_compressed_data()
    {
        var request = CreateRequest(Encoding.UTF8.GetBytes(Payload), "zstd");

        await Assert.ThrowsAsync<System.Text.DecoderFallbackException>(() => RequestBodyReader.ReadUtf8Async(request, 1024));
    }

    private static HttpRequest CreateRequest(
        byte[] body,
        string? contentEncoding,
        long? contentLength = null,
        bool chunked = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        // A chunked request has no Content-Length, so the reader must count the
        // streamed body instead of trusting a declared length.
        context.Request.ContentLength = contentLength ?? (chunked ? (long?)null : body.Length);
        if (chunked) context.Request.Headers.TransferEncoding = "chunked";
        if (contentEncoding is not null) context.Request.Headers.ContentEncoding = contentEncoding;
        return context.Request;
    }

    private static byte[] CompressZstd(byte[] value)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(value).ToArray();
    }

    private static byte[] CompressGzip(byte[] value)
    {
        using var result = new MemoryStream();
        using (var gzip = new GZipStream(result, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(value, 0, value.Length);
        }

        return result.ToArray();
    }

    private sealed class AsyncOnlyRequestBody(byte[] bytes) : Stream
    {
        private int _offset;
        public int LargestReadSize { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LargestReadSize = Math.Max(LargestReadSize, buffer.Length);
            var count = Math.Min(buffer.Length, bytes.Length - _offset);
            bytes.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return ValueTask.FromResult(count);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
