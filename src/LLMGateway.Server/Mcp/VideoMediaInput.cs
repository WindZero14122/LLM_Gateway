using System.Net;

namespace LLMGateway.Server.Mcp;

/// <summary>Validated video sources accepted by trusted in-process analysis.</summary>
public sealed record VideoMediaInput(string Url, string? MimeType, long? InlineBytes)
{
    public const int MaxInlineBytes = 6 * 1024 * 1024;

    private static readonly HashSet<string> AllowedMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "video/mp4", "video/webm", "video/quicktime", "video/x-msvideo", "video/mpeg",
        "video/3gpp", "video/3gpp2", "video/x-matroska", "video/matroska", "video/x-ms-wmv", "video/x-flv"
    };

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".webm", ".mov", ".avi", ".mpg", ".mpeg", ".3gp", ".3gpp", ".3g2", ".mkv", ".wmv", ".flv"
    };

    /// <summary>
    /// Accept one bounded video data URL or an HTTPS URL. Remote URLs are passed
    /// through to the selected provider; the gateway does not download them.
    /// </summary>
    public static VideoMediaInput Parse(string input, string? mimeType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);

        if (input.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var maxEncodedLength = checked(((MaxInlineBytes + 2) / 3) * 4);
            if (input.Length > maxEncodedLength + 64)
            {
                throw new ArgumentException("video_too_large");
            }

            var comma = input.IndexOf(',');
            if (comma < 0)
            {
                throw new ArgumentException("invalid_video_data_url");
            }

            var header = input[..comma];
            const string base64Suffix = ";base64";
            if (!header.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                !header.EndsWith(base64Suffix, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("unsupported_video_data_url");
            }

            var declaredMime = header[5..^base64Suffix.Length];
            if (!AllowedMimeTypes.Contains(declaredMime) ||
                (!string.IsNullOrWhiteSpace(mimeType) && !string.Equals(declaredMime, mimeType.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("unsupported_video_mime_type");
            }

            var payload = input[(comma + 1)..];
            if (payload.Length > maxEncodedLength)
            {
                throw new ArgumentException("video_too_large");
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(payload);
            }
            catch (FormatException)
            {
                throw new ArgumentException("invalid_video_base64");
            }

            if (bytes.Length == 0 || bytes.Length > MaxInlineBytes)
            {
                throw new ArgumentException(bytes.Length == 0 ? "empty_video" : "video_too_large");
            }

            return new VideoMediaInput(input, declaredMime, bytes.Length);
        }

        if (input.Length > 8_192 ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            IsObviousPrivateHost(uri.Host))
        {
            throw new ArgumentException("invalid_video_url");
        }

        var normalizedMime = string.IsNullOrWhiteSpace(mimeType) ? MimeFromExtension(uri.AbsolutePath) : mimeType.Trim();
        if (normalizedMime is null || !AllowedMimeTypes.Contains(normalizedMime))
        {
            throw new ArgumentException("unsupported_video_mime_type");
        }

        return new VideoMediaInput(uri.AbsoluteUri, normalizedMime, null);
    }

    private static string? MimeFromExtension(string path)
        => Path.GetExtension(path) is { Length: > 0 } extension && AllowedExtensions.Contains(extension)
            ? extension.ToLowerInvariant() switch
            {
                ".mp4" or ".m4v" => "video/mp4",
                ".webm" => "video/webm",
                ".mov" => "video/quicktime",
                ".avi" => "video/x-msvideo",
                ".mpg" or ".mpeg" => "video/mpeg",
                ".3gp" or ".3gpp" => "video/3gpp",
                ".3g2" => "video/3gpp2",
                ".mkv" => "video/x-matroska",
                ".wmv" => "video/x-ms-wmv",
                ".flv" => "video/x-flv",
                _ => null
            }
            : null;

    private static bool IsObviousPrivateHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal)
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return bytes[0] is 0 or 10 or 127 ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168);
        }

        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && (bytes[0] & 0xfe) == 0xfc;
    }
}
