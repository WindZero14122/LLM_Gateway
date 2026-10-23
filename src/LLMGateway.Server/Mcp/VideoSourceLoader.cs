using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Server.Mcp;

public sealed record VideoSource(
    VideoMediaInput Media, string SourceId, long DurationMilliseconds, bool HasAudio);

public interface IVideoSourceLoader
{
    Task<VideoSource> LoadAsync(VideoMediaInput media, int maximumBytes, CancellationToken cancellationToken);
}

/// <summary>Bounded HTTPS retrieval, with public DNS results pinned to each actual connection.</summary>
public sealed class VideoSourceLoader : IVideoSourceLoader
{
    public async Task<VideoSource> LoadAsync(VideoMediaInput media, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(media);
        ValidateMaximumBytes(maximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        // The record is public: derive MIME and byte length again rather than trusting its cached fields.
        media = VideoMediaInput.Parse(media.Url, media.MimeType);
        if (!string.Equals(media.MimeType, "video/mp4", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(media.MimeType, "video/quicktime", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("video_metadata_container_not_supported");
        byte[] bytes;
        if (media.InlineBytes is not null)
        {
            if (media.InlineBytes > maximumBytes) throw new ArgumentException("video_too_large");
            bytes = Convert.FromBase64String(media.Url[(media.Url.IndexOf(',') + 1)..]);
            if (bytes.Length > maximumBytes) throw new ArgumentException("video_too_large");
        }
        else
        {
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ConnectCallback = ConnectPublicAsync
            };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            bytes = await DownloadAsync(client, media, maximumBytes, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var metadata = VideoSourceMetadata.Read(bytes);
        var inline = VideoMediaInput.Parse("data:" + media.MimeType + ";base64," + Convert.ToBase64String(bytes), media.MimeType);
        return new VideoSource(inline, "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            metadata.DurationMilliseconds, metadata.HasAudio);
    }

    internal static async Task<byte[]> DownloadAsync(HttpClient client, VideoMediaInput media, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(media);
        ValidateMaximumBytes(maximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        var uri = new Uri(media.Url);
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("invalid_video_url");
            _ = VideoMediaInput.Parse(uri.AbsoluteUri, media.MimeType);
            if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literalAddress) && !IsPublicAddress(literalAddress))
                throw new HttpRequestException("video_private_address");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects == 3 || response.Headers.Location is not { } location)
                    throw new ArgumentException("video_redirect_limit");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maximumBytes) throw new ArgumentException("video_too_large");
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is not null && !string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(contentType, media.MimeType, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("video_content_type_mismatch");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                if (output.Length + count > maximumBytes) throw new ArgumentException("video_too_large");
                output.Write(buffer, 0, count);
            }
            if (output.Length == 0) throw new ArgumentException("empty_video");
            return output.ToArray();
        }
        throw new ArgumentException("video_redirect_limit");
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        ValidatePublicAddresses(addresses);
        // Connect to the exact validated address; HttpClient still supplies the original TLS host/SNI.
        var socket = new Socket(addresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(addresses[0], context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private static void ValidateMaximumBytes(int maximumBytes)
    {
        if (maximumBytes is < 1 or > VideoMediaInput.MaxInlineBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
    }

    internal static void ValidatePublicAddresses(IReadOnlyCollection<IPAddress> addresses)
    {
        if (addresses.Count == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("video_private_address");
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224 ||
                (b[0] == 100 && b[1] is >= 64 and <= 127) ||
                (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2) || (b[1] == 88 && b[2] == 99))) ||
                (b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) ||
                (b[0] == 203 && b[1] == 0 && b[2] == 113));
        // Conservative global-unicast policy: exclude IANA special-use blocks,
        // including transition mechanisms which can encode an internal IPv4 destination.
        // https://www.iana.org/assignments/iana-ipv6-special-registry/
        return address.AddressFamily == AddressFamily.InterNetworkV6 && (b[0] & 0xe0) == 0x20 &&
            address.ScopeId == 0 &&
            !(b[0] == 0x20 && b[1] == 1 && b[2] < 2) && // 2001::/23
            !(b[0] == 0x20 && b[1] == 1 && b[2] == 0x0d && b[3] == 0xb8) &&
            !(b[0] == 0x20 && b[1] == 2) && // 6to4
            !(b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0); // 3fff::/20 documentation
    }
}

internal sealed record VideoSourceMetadata(long DurationMilliseconds, bool HasAudio)
{
    internal static VideoSourceMetadata Read(ReadOnlySpan<byte> bytes)
    {
        // ISO BMFF metadata inspection only: this does not decode or verify media samples.
        if (bytes.Length < 16 || Encoding.ASCII.GetString(bytes.Slice(4, 4)) != "ftyp")
            throw new ArgumentException("video_metadata_container_not_supported");
        long duration = 0;
        var audio = false;
        var video = false;
        var atoms = 0;
        var movies = 0;
        var movieHeaders = 0;
        Walk(bytes, "root", 0);
        if (!video || duration <= 0 || duration > 7_200_000) throw new ArgumentException("invalid_video_source_metadata");
        return new VideoSourceMetadata(duration, audio);

        void Walk(ReadOnlySpan<byte> data, string parent, int depth)
        {
            var offset = 0;
            while (offset < data.Length)
            {
                if (++atoms > 10_000 || data.Length - offset < 8) throw new ArgumentException("invalid_video_source_metadata");
                var atom = data[offset..];
                ulong size = BinaryPrimitives.ReadUInt32BigEndian(atom);
                var header = 8;
                if (size == 1)
                {
                    if (atom.Length < 16) throw new ArgumentException("invalid_video_source_metadata");
                    size = BinaryPrimitives.ReadUInt64BigEndian(atom.Slice(8)); header = 16;
                }
                if (size == 0) size = (ulong)atom.Length;
                if (size < (ulong)header || size > (ulong)atom.Length) throw new ArgumentException("invalid_video_source_metadata");
                var type = Encoding.ASCII.GetString(atom.Slice(4, 4));
                var payload = atom.Slice(header, (int)size - header);
                if (type == "ftyp")
                {
                    if (parent != "root" || offset != 0 || payload.Length < 8 || payload.Length % 4 != 0)
                        throw new ArgumentException("invalid_video_source_metadata");
                }
                else if (type is "moov" or "trak" or "mdia")
                {
                    if (depth >= 3 || (type == "moov" && (parent != "root" || ++movies != 1)) ||
                        (type == "trak" && parent != "moov") || (type == "mdia" && parent != "trak"))
                        throw new ArgumentException("invalid_video_source_metadata");
                    Walk(payload, type, depth + 1);
                }
                else if (type == "mvhd")
                {
                    if (parent != "moov" || ++movieHeaders != 1 || payload.Length < 100 ||
                        payload[0] > 1 || (payload[0] == 1 && payload.Length < 112))
                        throw new ArgumentException("invalid_video_source_metadata");
                    var scale = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(payload[0] == 1 ? 20 : 12));
                    ulong ticks = payload[0] == 1 ? BinaryPrimitives.ReadUInt64BigEndian(payload.Slice(24)) :
                        BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(16));
                    if (scale == 0 || ticks == 0 || ticks == (payload[0] == 1 ? ulong.MaxValue : uint.MaxValue) || ticks > 7_200UL * scale)
                        throw new ArgumentException("invalid_video_source_metadata");
                    duration = (long)(ticks * 1000UL / scale);
                }
                else if (type == "hdlr")
                {
                    if (parent != "mdia" || payload.Length < 24 || payload[0] != 0)
                        throw new ArgumentException("invalid_video_source_metadata");
                    var handler = Encoding.ASCII.GetString(payload.Slice(8, 4));
                    audio |= handler == "soun"; video |= handler == "vide";
                }
                offset += (int)size;
            }
        }
    }
}
