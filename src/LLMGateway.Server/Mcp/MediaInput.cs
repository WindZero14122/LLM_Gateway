namespace LLMGateway.Server.Mcp;

/// <summary>
/// 图片输入解析：data URL / http(s) URL / 本地绝对路径 → (mime, bytes)。
/// 相对路径被拒绝（CWD 歧义）；扩展名白名单 + 20 MiB 上限。
/// 未来视频/音频识别复用同一模式。
/// </summary>
public static class MediaInput
{
    public const long MaxImageBytes = 20 * 1024 * 1024; // 20 MiB

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tiff"
    };

    private static readonly HashSet<string> AllowedImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/bmp", "image/tiff"
    };

    /// <summary>解析输入为 (MIME, 字节)。失败抛 ArgumentException（消息为机器可读错误码）。</summary>
    public static async Task<(string MimeType, byte[] Bytes)> ResolveAsync(
        string image,
        HttpClient httpClient,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        ArgumentNullException.ThrowIfNull(httpClient);

        if (image.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveDataUrl(image);
        }

        if (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            image.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveHttpUrlAsync(image, httpClient, cancellationToken).ConfigureAwait(false);
        }

        // 本地绝对路径（Windows: C:\...；POSIX: /...）。相对路径一律拒绝。
        if (Path.IsPathRooted(image))
        {
            return await ResolveLocalFileAsync(image, cancellationToken).ConfigureAwait(false);
        }

        throw new ArgumentException("relative_path_not_allowed");
    }

    public static string ToDataUrl(string mimeType, byte[] bytes)
        => "data:" + mimeType + ";base64," + Convert.ToBase64String(bytes);

    private static (string MimeType, byte[] Bytes) ResolveDataUrl(string image)
    {
        var comma = image.IndexOf(',');
        if (comma < 0)
        {
            throw new ArgumentException("invalid_data_url");
        }

        var header = image[..comma];
        var payload = image[(comma + 1)..];
        if (!header.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            !header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("unsupported_data_url");
        }

        var mimePart = header[5..^7]; // 去掉 "data:" 与 ";base64"
        if (string.IsNullOrWhiteSpace(mimePart) || !AllowedImageMimeTypes.Contains(mimePart))
        {
            throw new ArgumentException("unsupported_media_type");
        }

        if (IsBase64PayloadTooLarge(payload.Length, MaxImageBytes))
        {
            throw new ArgumentException("image_too_large");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            throw new ArgumentException("invalid_base64");
        }

        if (bytes.Length > MaxImageBytes)
        {
            throw new ArgumentException("image_too_large");
        }

        return (mimePart, bytes);
    }

    private static async Task<(string MimeType, byte[] Bytes)> ResolveHttpUrlAsync(
        string image,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(image, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ArgumentException("download_failed_http_" + (int)response.StatusCode);
        }

        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength is > MaxImageBytes)
        {
            throw new ArgumentException("image_too_large");
        }

        var mime = response.Content.Headers.ContentType?.MediaType ?? "image/png";
        if (!AllowedImageMimeTypes.Contains(mime))
        {
            throw new ArgumentException("unsupported_media_type");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = await ReadAtMostAsync(stream, MaxImageBytes, cancellationToken).ConfigureAwait(false);

        return (mime, bytes);
    }

    private static async Task<(string MimeType, byte[] Bytes)> ResolveLocalFileAsync(
        string image,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(image);
        if (string.IsNullOrEmpty(extension) || !AllowedImageExtensions.Contains(extension))
        {
            throw new ArgumentException("unsupported_file_extension");
        }

        var info = new FileInfo(image);
        if (!info.Exists)
        {
            throw new ArgumentException("file_not_found");
        }

        if (info.Length > MaxImageBytes)
        {
            throw new ArgumentException("image_too_large");
        }

        var bytes = await File.ReadAllBytesAsync(image, cancellationToken).ConfigureAwait(false);
        if (bytes.Length > MaxImageBytes)
        {
            throw new ArgumentException("image_too_large");
        }

        return (MimeFromExtension(extension), bytes);
    }

    internal static bool IsBase64PayloadTooLarge(int payloadLength, long maxBytes)
    {
        if (payloadLength < 0 || maxBytes < 0)
        {
            return true;
        }

        var maximumEncodedLength = checked(((maxBytes + 2) / 3) * 4);
        return payloadLength > maximumEncodedLength;
    }

    internal static async Task<byte[]> ReadAtMostAsync(
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        using var output = new MemoryStream((int)Math.Min(maxBytes, 64 * 1024L));
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToArray();
            }

            total = checked(total + read);
            if (total > maxBytes)
            {
                throw new ArgumentException("image_too_large");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static string MimeFromExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".tiff" => "image/tiff",
        _ => "image/png"
    };
}
