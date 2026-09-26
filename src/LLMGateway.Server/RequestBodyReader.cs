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

        if (request.ContentLength is > 0 && request.ContentLength.Value > maxBytes)
        {
            throw new RequestBodyTooLargeException(maxBytes);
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
                    throw new RequestBodyTooLargeException(maxBytes);
                }

                await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            body.Position = 0;
            await using var content = decompressor is null
                ? body
                : await DecompressAsync(body, decompressor, maxBytes, cancellationToken).ConfigureAwait(false);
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
                        if (result.Length + read > maxBytes) throw new RequestBodyTooLargeException(maxBytes);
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
}

/// <summary>The request declares a Content-Encoding the gateway cannot decode.</summary>
internal sealed class UnsupportedRequestBodyEncodingException(string encoding)
    : Exception($"The request Content-Encoding '{encoding}' is not supported.");

internal sealed class RequestBodyTooLargeException(long maxBytes)
    : Exception($"The request body exceeds the {maxBytes} byte limit.");
