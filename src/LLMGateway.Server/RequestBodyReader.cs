using System.Buffers;
using System.Text;

namespace LLMGateway.Server;

/// <summary>
/// Reads a request body while enforcing a byte limit even when the request is
/// sent with chunked transfer encoding (and therefore has no Content-Length).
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
            using var reader = new StreamReader(
                body,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

internal sealed class RequestBodyTooLargeException(long maxBytes)
    : Exception($"The request body exceeds the {maxBytes} byte limit.");
