using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class VideoSourceLoaderTests
{
    [Fact]
    public async Task Built_in_mp4_is_inspected_and_hashed_without_decoding()
    {
        var result = await new VideoSourceLoader().LoadAsync(VideoMediaInput.Parse(VideoTestAsset.DataUrl), 100_000, CancellationToken.None);
        Assert.Equal(42, result.DurationMilliseconds);
        Assert.False(result.HasAudio);
        Assert.StartsWith("sha256:", result.SourceId, StringComparison.Ordinal);
        Assert.Equal(VideoTestAsset.ByteLength, result.Media.InlineBytes);
        Assert.Equal(VideoTestAsset.DataUrl, result.Media.Url);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Inspects_movie_header_versions_and_track_handlers(bool versionOne, bool hasAudio)
    {
        var result = VideoSourceMetadata.Read(Movie(123_000, 1000, versionOne, hasAudio));
        Assert.Equal(123_000, result.DurationMilliseconds);
        Assert.Equal(hasAudio, result.HasAudio);
    }

    [Fact]
    public void Accepts_exact_two_hour_limit_and_large_timescale_without_overflow()
    {
        Assert.Equal(7_200_000, VideoSourceMetadata.Read(Movie(7_200_000, 1000, true)).DurationMilliseconds);
        Assert.Equal(7_200_000, VideoSourceMetadata.Read(Movie(7_200UL * uint.MaxValue, uint.MaxValue, true)).DurationMilliseconds);
    }

    [Theory]
    [InlineData(0UL, 1000U, false)]
    [InlineData(1000UL, 0U, false)]
    [InlineData(7_200_001UL, 1000U, true)]
    [InlineData(ulong.MaxValue, 1000U, true)]
    [InlineData(uint.MaxValue, uint.MaxValue, false)]
    public void Rejects_invalid_or_indefinite_duration(ulong ticks, uint scale, bool versionOne)
        => Assert.Throws<ArgumentException>(() => VideoSourceMetadata.Read(Movie(ticks, scale, versionOne)));

    [Fact]
    public void Rejects_audio_only_and_missing_or_duplicate_movie_headers()
    {
        Assert.Throws<ArgumentException>(() => VideoSourceMetadata.Read(Join(Ftyp(), Atom("moov", Header(1000, 1000), Track("soun")))));
        Assert.Throws<ArgumentException>(() => VideoSourceMetadata.Read(Join(Ftyp(), Atom("moov", Track("vide")))));
        Assert.Throws<ArgumentException>(() => VideoSourceMetadata.Read(Join(Ftyp(), Atom("moov", Header(1000, 1000), Header(1000, 1000), Track("vide")))));
    }

    [Fact]
    public void Rejects_atom_ranges_extended_size_overflow_truncation_and_nesting()
    {
        var oversized = Atom("free", []);
        BinaryPrimitives.WriteUInt32BigEndian(oversized, uint.MaxValue);
        var extended = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(extended, 1);
        Encoding.ASCII.GetBytes("free").CopyTo(extended, 4);
        BinaryPrimitives.WriteUInt64BigEndian(extended.AsSpan(8), ulong.MaxValue);
        foreach (var tail in new[]
        {
            oversized, extended, new byte[7], Atom("free", [1])[..^1],
            Atom("moov", Atom("moov", Atom("moov", Atom("moov", [])))),
            Atom("moov", Atom("mvhd", new byte[99]), Track("vide")),
            Atom("moov", Header(1000, 1000), Atom("trak", Atom("mdia", Atom("hdlr", new byte[11]))))
        })
            Assert.Throws<ArgumentException>(() => VideoSourceMetadata.Read(Join(Ftyp(), tail)));
    }

    [Fact]
    public void Caps_atom_count_and_rejects_non_bmff_bytes()
    {
        var boxes = Enumerable.Range(0, 10_001).Select(_ => Atom("free", [])).ToArray();
        Assert.Throws<ArgumentException>(() => VideoSourceMetadata.Read(Join(Ftyp(), Join(boxes))));
        Assert.Throws<ArgumentException>(() => VideoSourceMetadata.Read("not a supported video container"u8));
    }

    [Fact]
    public async Task Inline_loading_revalidates_public_record_and_byte_limit()
    {
        var media = new VideoMediaInput(VideoTestAsset.DataUrl, "video/mp4", 1);
        await Assert.ThrowsAsync<ArgumentException>(() => new VideoSourceLoader().LoadAsync(media, 10, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => new VideoSourceLoader().LoadAsync(
            VideoMediaInput.Parse("data:video/webm;base64,AQID"), 100, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new VideoSourceLoader().LoadAsync(media, 0, CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new VideoSourceLoader().LoadAsync(media, 100, cancellation.Token));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.0.1")]
    [InlineData("192.0.0.10")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::ffff:192.168.0.1")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("2001::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("3fff::1")]
    public void Rejects_nonpublic_and_transition_addresses(string address)
        => Assert.False(VideoSourceLoader.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("192.0.3.1")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2001:4860:4860::8888")]
    public void Allows_normal_global_unicast_addresses(string address)
        => Assert.True(VideoSourceLoader.IsPublicAddress(IPAddress.Parse(address)));

    [Fact]
    public void Every_resolved_address_must_be_public()
    {
        VideoSourceLoader.ValidatePublicAddresses([IPAddress.Parse("8.8.8.8"), IPAddress.Parse("1.1.1.1")]);
        Assert.Throws<HttpRequestException>(() => VideoSourceLoader.ValidatePublicAddresses([]));
        Assert.Throws<HttpRequestException>(() => VideoSourceLoader.ValidatePublicAddresses([IPAddress.Parse("8.8.8.8"), IPAddress.Loopback]));
    }

    [Fact]
    public async Task Download_follows_at_most_three_https_redirects()
    {
        var seen = new List<Uri>();
        using var client = Client(request =>
        {
            seen.Add(request.RequestUri!);
            return seen.Count <= 3 ? Redirect("/next" + seen.Count) : Response([1, 2, 3]);
        });
        Assert.Equal(new byte[] { 1, 2, 3 }, await Download(client));
        Assert.Equal(4, seen.Count);
        Assert.All(seen, uri => Assert.Equal("https", uri.Scheme));

        var calls = 0;
        using var loop = Client(_ => { calls++; return Redirect("/loop"); });
        await Assert.ThrowsAsync<ArgumentException>(() => Download(loop));
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("http://media.example.com/video.mp4")]
    [InlineData("https://localhost/video.mp4")]
    [InlineData("https://127.0.0.1/video.mp4")]
    [InlineData("https://192.0.2.1/video.mp4")]
    [InlineData("https://[2002:7f00:1::1]/video.mp4")]
    [InlineData("https://user:pass@media.example.com/video.mp4")]
    [InlineData("data:video/mp4;base64,AQID")]
    public async Task Redirect_target_is_validated_before_a_second_get(string location)
    {
        var calls = 0;
        using var client = Client(_ => { calls++; return Redirect(location); });
        await Assert.ThrowsAnyAsync<Exception>(() => Download(client));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Download_bounds_streams_without_content_length_and_rejects_empty_and_mismatched_content()
    {
        using var tooLarge = Client(_ => Response(new byte[11], unknownLength: true));
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => Download(tooLarge, 10));
        Assert.Equal("video_too_large", exception.Message);
        using var exact = Client(_ => Response(new byte[10], unknownLength: true));
        Assert.Equal(10, (await Download(exact, 10)).Length);
        using var knownLarge = Client(_ => Response(new byte[11]));
        await Assert.ThrowsAsync<ArgumentException>(() => Download(knownLarge, 10));
        using var empty = Client(_ => Response([]));
        Assert.Equal("empty_video", (await Assert.ThrowsAsync<ArgumentException>(() => Download(empty))).Message);
        using var mismatch = Client(_ => Response([1], contentType: "text/html"));
        Assert.Equal("video_content_type_mismatch", (await Assert.ThrowsAsync<ArgumentException>(() => Download(mismatch))).Message);
        using var generic = Client(_ => Response([1], contentType: "application/octet-stream"));
        Assert.Single(await Download(generic));
    }

    [Fact]
    public async Task Download_observes_cancellation_while_reading_body()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CancellingStream(cancellation)) });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Download(client, 100, cancellation.Token));
    }

    private static Task<byte[]> Download(HttpClient client, int maximumBytes = 100, CancellationToken token = default)
        => VideoSourceLoader.DownloadAsync(client, VideoMediaInput.Parse("https://media.example.com/video.mp4"), maximumBytes, token);

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> reply) => new(new Handler(reply));
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(reply(request));
        }
    }

    private static HttpResponseMessage Redirect(string location)
        => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    private static HttpResponseMessage Response(byte[] bytes, bool unknownLength = false, string contentType = "video/mp4")
    {
        HttpContent content = unknownLength ? new StreamContent(new NonSeekingStream(bytes)) : new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private class NonSeekingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class CancellingStream(CancellationTokenSource cancellation) : NonSeekingStream([])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromCanceled<int>(cancellationToken);
        }
    }

    private static byte[] Movie(ulong ticks, uint scale, bool versionOne = false, bool audio = false)
        => Join(Ftyp(), Atom("moov", Header(ticks, scale, versionOne), Track("vide"), audio ? Track("soun") : []));

    private static byte[] Ftyp() => Atom("ftyp", "isom\0\0\0\0"u8.ToArray());
    private static byte[] Header(ulong ticks, uint scale, bool versionOne = false)
    {
        var payload = new byte[versionOne ? 112 : 100];
        payload[0] = versionOne ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(versionOne ? 20 : 12), scale);
        if (versionOne) BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(24), ticks);
        else BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16), checked((uint)ticks));
        return Atom("mvhd", payload);
    }

    private static byte[] Track(string handler)
    {
        var payload = new byte[24];
        Encoding.ASCII.GetBytes(handler).CopyTo(payload, 8);
        return Atom("trak", Atom("mdia", Atom("hdlr", payload)));
    }

    private static byte[] Atom(string type, params byte[][] parts)
    {
        var payload = Join(parts);
        var result = new byte[payload.Length + 8];
        BinaryPrimitives.WriteUInt32BigEndian(result, checked((uint)result.Length));
        Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
        payload.CopyTo(result, 8);
        return result;
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();
}
