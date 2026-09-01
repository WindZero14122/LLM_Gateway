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

    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response);
    }
}
