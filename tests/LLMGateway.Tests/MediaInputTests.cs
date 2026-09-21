using System.Net;
using System.Text;
using LLMGateway.Server.Mcp;

namespace LLMGateway.Tests;

/// <summary>MediaInput 解析：data URL / http URL / 本地路径 / 相对路径拒绝 / 扩展名 / 超限。</summary>
public sealed class MediaInputTests
{
    private static readonly byte[] TinyPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task DataUrl_RoundTrips()
    {
        var dataUrl = "data:image/png;base64," + Convert.ToBase64String(TinyPng);
        using var client = new HttpClient();
        var (mime, bytes) = await MediaInput.ResolveAsync(dataUrl, client);
        Assert.Equal("image/png", mime);
        Assert.Equal(TinyPng, bytes);
    }

    [Fact]
    public async Task DataUrl_UnsupportedMime_Throws()
    {
        var dataUrl = "data:application/pdf;base64," + Convert.ToBase64String(TinyPng);
        using var client = new HttpClient();
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => MediaInput.ResolveAsync(dataUrl, client));
        Assert.Equal("unsupported_media_type", exception.Message);
    }

    [Fact]
    public async Task DataUrl_InvalidBase64_Throws()
    {
        using var client = new HttpClient();
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => MediaInput.ResolveAsync("data:image/png;base64,!!!not-base64!!!", client));
        Assert.Equal("invalid_base64", exception.Message);
    }

    [Fact]
    public async Task HttpUrl_DownloadsBytes()
    {
        using var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(TinyPng)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") }
            }
        });
        using var client = new HttpClient(handler);
        var (mime, bytes) = await MediaInput.ResolveAsync("https://example.com/pic.png", client);
        Assert.Equal("image/png", mime);
        Assert.Equal(TinyPng, bytes);
    }

    [Fact]
    public async Task HttpUrl_NonImageContentType_Throws()
    {
        using var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html></html>", Encoding.UTF8, "text/html")
        });
        using var client = new HttpClient(handler);
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => MediaInput.ResolveAsync("https://example.com/page", client));
        Assert.Equal("unsupported_media_type", exception.Message);
    }

    [Fact]
    public async Task HttpUrl_ErrorStatus_Throws()
    {
        using var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => MediaInput.ResolveAsync("https://example.com/missing.png", client));
        Assert.StartsWith("download_failed_http_", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalFile_ReadsBytes()
    {
        var path = Path.Combine(Path.GetTempPath(), "llm-media-test-" + Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllBytesAsync(path, TinyPng);
        try
        {
            using var client = new HttpClient();
            var (mime, bytes) = await MediaInput.ResolveAsync(path, client);
            Assert.Equal("image/png", mime);
            Assert.Equal(TinyPng, bytes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LocalFile_UnsupportedExtension_Throws()
    {
        var path = Path.Combine(Path.GetTempPath(), "llm-media-test-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(path, "not an image");
        try
        {
            using var client = new HttpClient();
            var exception = await Assert.ThrowsAsync<ArgumentException>(() => MediaInput.ResolveAsync(path, client));
            Assert.Equal("unsupported_file_extension", exception.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LocalFile_Missing_Throws()
    {
        using var client = new HttpClient();
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => MediaInput.ResolveAsync("C:\\definitely\\missing.png", client));
        Assert.Equal("file_not_found", exception.Message);
    }

    [Fact]
    public async Task RelativePath_Rejected()
    {
        using var client = new HttpClient();
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => MediaInput.ResolveAsync("images/photo.png", client));
        Assert.Equal("relative_path_not_allowed", exception.Message);
    }

    [Fact]
    public void Base64LengthCheck_RejectsBeforeDecodingOversizedPayload()
    {
        Assert.False(MediaInput.IsBase64PayloadTooLarge(payloadLength: 4, maxBytes: 3));
        Assert.True(MediaInput.IsBase64PayloadTooLarge(payloadLength: 5, maxBytes: 3));
    }

    [Fact]
    public async Task BoundedReader_RejectsChunkedContentPastLimit()
    {
        await using var source = new NonSeekableRepeatingStream(length: 5);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            MediaInput.ReadAtMostAsync(source, maxBytes: 4));

        Assert.Equal("image_too_large", exception.Message);
    }

    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response);
    }

    private sealed class NonSeekableRepeatingStream(long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, length - _position);
            if (read <= 0)
            {
                return 0;
            }

            Array.Fill(buffer, (byte)0x41, offset, read);
            _position += read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, length - _position);
            if (read <= 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[..read].Fill(0x41);
            _position += read;
            return ValueTask.FromResult(read);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
