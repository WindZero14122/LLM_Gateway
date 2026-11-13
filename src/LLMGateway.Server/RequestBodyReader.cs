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
    public static async Task<string> ReadUtf8Async(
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

        if (request.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            throw new RequestBodyTooLargeException(
                maxBytes,
                contentLength,
                RequestBodyTooLargeFailurePhase.ContentLength,
                contentEncoding,
                isChunked);
        }

        var decompressor = ResolveDecompression(request);

        await using var body = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long total = 0;
        try
        {
            while (true)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    throw new RequestBodyTooLargeException(
                        maxBytes,
                        total,
                        RequestBodyTooLargeFailurePhase.RequestBody,
                        contentEncoding,
                        isChunked);
                }

                await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            body.Position = 0;
            await using var content = decompressor is null
                ? body
                : await DecompressAsync(
                    body,
                    decompressor,
                    maxBytes,
                    contentEncoding,
                    isChunked,
                    cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(
                content,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Func<Stream, long, Stream>? ResolveDecompression(HttpRequest request)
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
            return static (source, _) => new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        }

        if (encoding.Equals("zstd", StringComparison.OrdinalIgnoreCase))
        {
            return static (source, maxBytes) => new ZstdSharp.DecompressionStream(source, (int)maxBytes, leaveOpen: true);
        }

        throw new UnsupportedRequestBodyEncodingException(encoding);
    }

    private static async Task<Stream> DecompressAsync(
        Stream source,
        Func<Stream, long, Stream> decompressor,
        long maxBytes,
        string? contentEncoding,
        bool isChunked,
        CancellationToken cancellationToken)
    {
        var result = new MemoryStream();
        try
        {
            await using (var decompressed = decompressor(source, maxBytes))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (true)
                    {
                        var read = await decompressed.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                        if (read == 0) break;
                        var observedBytes = result.Length + read;
                        if (observedBytes > maxBytes)
                        {
                            throw new RequestBodyTooLargeException(
                                maxBytes,
                                observedBytes,
                                RequestBodyTooLargeFailurePhase.DecompressedBody,
                                contentEncoding,
                                isChunked);
                        }
                        await result.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            result.Position = 0;
            return result;
        }
        catch (Exception exception) when (exception is InvalidDataException or ZstdSharp.ZstdException)
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw new DecoderFallbackException("The compressed request body could not be decompressed.", exception);
        }
        catch
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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
