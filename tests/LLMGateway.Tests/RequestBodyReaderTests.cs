using System.IO.Compression;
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

    [Fact]
    public async Task Reads_an_uncompressed_body()
    {
        var request = CreateRequest(Encoding.UTF8.GetBytes(Payload), contentEncoding: null);

        Assert.Equal(Payload, await RequestBodyReader.ReadUtf8Async(request, 1024));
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

        await Assert.ThrowsAsync<RequestBodyTooLargeException>(() => RequestBodyReader.ReadUtf8Async(request, 4096));
    }

    [Fact]
    public async Task Refuses_a_body_that_is_not_valid_compressed_data()
    {
        var request = CreateRequest(Encoding.UTF8.GetBytes(Payload), "zstd");

        await Assert.ThrowsAsync<System.Text.DecoderFallbackException>(() => RequestBodyReader.ReadUtf8Async(request, 1024));
    }

    private static HttpRequest CreateRequest(byte[] body, string? contentEncoding)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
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
}
