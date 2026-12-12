using System.Buffers.Binary;
using LLMGateway.Infrastructure;

namespace LLMGateway.App;

internal enum MainWindowBackgroundImageError
{
    None = 0,
    InvalidPath = 1,
    FileNotFound = 2,
    EmptyFile = 3,
    FileTooLarge = 4,
    UnsupportedFormat = 5,
    CorruptOrUnreadableImage = 6,
    DimensionsOutOfRange = 7,
    StorageWriteFailed = 8
}

internal readonly record struct MainWindowBackgroundImageHeader(
    bool IsValid,
    MainWindowBackgroundImageError Error,
    int Width,
    int Height,
    string CanonicalExtension);

internal readonly record struct MainWindowBackgroundImageImportResult(
    bool Succeeded,
    MainWindowBackgroundImageError Error,
    string? ErrorMessage,
    string? FileName,
    string? DisplayName,
    int Width,
    int Height,
    int ByteLength);

internal sealed class MainWindowBackgroundImageStore
{
    internal const string SubdirectoryName = "appearance";
    internal const string ManagedFilePrefix = "background-";
    internal const int MaxImageBytes = 10 * 1024 * 1024;
    internal const int MaxImageDimension = 8192;
    internal const long MaxImagePixels = 36_000_000L;
    internal const int MaxDisplayNameLength = 120;
    internal const int MaxStoredFileNameLength = 80;
    internal const int WindowDecodePixelWidth = 1920;
    internal const int PreviewDecodePixelWidth = 480;

    internal static readonly IReadOnlyList<string> AllowedExtensions =
    [
        ".png",
        ".jpg",
        ".jpeg",
        ".webp",
        ".bmp"
    ];

    internal string AppearanceDirectory { get; }

    internal MainWindowBackgroundImageStore(IDataDirectoryProvider dataDirectories)
        : this((dataDirectories ?? throw new ArgumentNullException(nameof(dataDirectories))).GetFilePath(SubdirectoryName))
    {
    }

    internal MainWindowBackgroundImageStore(string appearanceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appearanceDirectory);
        AppearanceDirectory = Path.GetFullPath(appearanceDirectory);
    }

    internal static bool IsValidStoredFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > MaxStoredFileNameLength)
            return false;

        if (!string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal))
            return false;

        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            return false;

        var ext = Path.GetExtension(fileName);
        if (!IsAllowedCanonicalExtension(ext))
            return false;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        return stem is not null &&
            stem.StartsWith(ManagedFilePrefix, StringComparison.OrdinalIgnoreCase) &&
            stem.Length == ManagedFilePrefix.Length + 12 &&
            stem.AsSpan(ManagedFilePrefix.Length).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    }

    internal static string SanitizeDisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "已选图片";

        var fileName = Path.GetFileName(rawName.Trim());
        if (string.IsNullOrWhiteSpace(fileName))
            return "已选图片";

        var buffer = new char[fileName.Length];
        var count = 0;
        foreach (var ch in fileName)
        {
            if (!char.IsControl(ch))
                buffer[count++] = ch;
        }

        var cleaned = new string(buffer, 0, count).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            return "已选图片";

        if (cleaned.Length <= MaxDisplayNameLength)
            return cleaned;

        var ext = Path.GetExtension(cleaned);
        if (ext.Length is > 0 and < 16)
        {
            var maxStem = MaxDisplayNameLength - ext.Length - 3;
            if (maxStem > 8)
                return string.Concat(cleaned.AsSpan(0, maxStem), "...", ext);
        }

        return cleaned[..MaxDisplayNameLength];
    }

    internal static string FormatErrorMessage(MainWindowBackgroundImageError error) => error switch
    {
        MainWindowBackgroundImageError.InvalidPath => "图片路径无效，请重新选择本地图片。",
        MainWindowBackgroundImageError.FileNotFound => "所选图片文件不存在或无法访问。",
        MainWindowBackgroundImageError.EmptyFile => "所选图片文件为空，无法设为背景。",
        MainWindowBackgroundImageError.FileTooLarge => "图片文件过大（上限 10 MB），请选择更小的图片。",
        MainWindowBackgroundImageError.UnsupportedFormat => "不支持该图片格式，请选择 PNG、JPG、WebP 或 BMP 图片。",
        MainWindowBackgroundImageError.CorruptOrUnreadableImage => "图片内容损坏或无法解析，请选择其他图片。",
        MainWindowBackgroundImageError.DimensionsOutOfRange => "图片尺寸超出限制（单边不超过 8192 像素且总像素不超过 3600 万）。",
        MainWindowBackgroundImageError.StorageWriteFailed => "无法将背景图片保存到本地数据目录，请检查磁盘空间和权限。",
        _ => string.Empty
    };

    internal static MainWindowBackgroundImageHeader InspectImageHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            return FailedHeader(MainWindowBackgroundImageError.EmptyFile);

        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return InspectPng(bytes);

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return InspectJpeg(bytes);

        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
            return InspectWebp(bytes);

        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            return InspectBmp(bytes);

        return FailedHeader(MainWindowBackgroundImageError.UnsupportedFormat);
    }

    internal Task<MainWindowBackgroundImageImportResult> ImportAsync(string sourcePath, CancellationToken cancellationToken = default)
        => Task.Run(() => Import(sourcePath, cancellationToken), cancellationToken);

    internal MainWindowBackgroundImageImportResult Import(string sourcePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return FailedImport(MainWindowBackgroundImageError.InvalidPath);

        string fullSourcePath;
        try
        {
            fullSourcePath = Path.GetFullPath(sourcePath.Trim());
        }
        catch (Exception)
        {
            return FailedImport(MainWindowBackgroundImageError.InvalidPath);
        }

        if (!File.Exists(fullSourcePath))
            return FailedImport(MainWindowBackgroundImageError.FileNotFound);

        byte[] bytes;
        try
        {
            using var stream = new FileStream(
                fullSourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);

            var read = ReadBoundedBytes(stream, MaxImageBytes, out var exceededLimit, cancellationToken);
            if (exceededLimit)
                return FailedImport(MainWindowBackgroundImageError.FileTooLarge);

            bytes = read;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return FailedImport(MainWindowBackgroundImageError.FileNotFound);
        }
        catch (DirectoryNotFoundException)
        {
            return FailedImport(MainWindowBackgroundImageError.FileNotFound);
        }
        catch (Exception)
        {
            return FailedImport(MainWindowBackgroundImageError.CorruptOrUnreadableImage);
        }

        if (bytes.Length == 0)
            return FailedImport(MainWindowBackgroundImageError.EmptyFile);

        var header = InspectImageHeader(bytes);
        if (!header.IsValid)
            return FailedImport(header.Error);

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(AppearanceDirectory);
            if (IsReparsePoint(AppearanceDirectory))
                return FailedImport(MainWindowBackgroundImageError.StorageWriteFailed);

            var storedFileName = $"{ManagedFilePrefix}{Guid.NewGuid():N}"[..(ManagedFilePrefix.Length + 12)] + header.CanonicalExtension;
            var targetPath = Path.GetFullPath(Path.Combine(AppearanceDirectory, storedFileName));
            if (!IsPathStrictlyInsideAppearanceDirectory(targetPath))
                return FailedImport(MainWindowBackgroundImageError.StorageWriteFailed);

            tempPath = Path.Combine(AppearanceDirectory, $".{storedFileName}.{Guid.NewGuid():N}.tmp");
            using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                output.Write(bytes, 0, bytes.Length);
                output.Flush(flushToDisk: false);
            }

            File.Move(tempPath, targetPath, overwrite: false);
            tempPath = null;

            return new MainWindowBackgroundImageImportResult(
                Succeeded: true,
                Error: MainWindowBackgroundImageError.None,
                ErrorMessage: null,
                FileName: storedFileName,
                DisplayName: SanitizeDisplayName(fullSourcePath),
                Width: header.Width,
                Height: header.Height,
                ByteLength: bytes.Length);
        }
        catch (Exception)
        {
            TryDeleteFile(tempPath);
            return FailedImport(MainWindowBackgroundImageError.StorageWriteFailed);
        }
    }

    internal string? TryResolveStoredImagePath(string? storedFileName)
    {
        if (!IsValidStoredFileName(storedFileName))
            return null;

        try
        {
            if (!Directory.Exists(AppearanceDirectory) || IsReparsePoint(AppearanceDirectory))
                return null;

            var candidate = Path.GetFullPath(Path.Combine(AppearanceDirectory, storedFileName!));
            if (!IsPathStrictlyInsideAppearanceDirectory(candidate))
                return null;

            var info = new FileInfo(candidate);
            if (!info.Exists)
                return null;

            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return null;

            if (info.Length <= 0 || info.Length > MaxImageBytes)
                return null;

            return candidate;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal Task<byte[]?> TryReadValidatedStoredImageBytesAsync(string? storedFileName, CancellationToken cancellationToken = default)
        => Task.Run(() => TryReadValidatedStoredImageBytes(storedFileName, cancellationToken), cancellationToken);

    internal byte[]? TryReadValidatedStoredImageBytes(string? storedFileName, CancellationToken cancellationToken = default)
    {
        var path = TryResolveStoredImagePath(storedFileName);
        if (path is null)
            return null;

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);

            var bytes = ReadBoundedBytes(stream, MaxImageBytes, out var exceededLimit, cancellationToken);
            if (exceededLimit || bytes.Length == 0)
                return null;

            var header = InspectImageHeader(bytes);
            return header.IsValid ? bytes : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal void DeleteStoredFileBestEffort(string? storedFileName)
    {
        if (!IsValidStoredFileName(storedFileName))
            return;

        try
        {
            if (!Directory.Exists(AppearanceDirectory) || IsReparsePoint(AppearanceDirectory))
                return;

            var candidate = Path.GetFullPath(Path.Combine(AppearanceDirectory, storedFileName!));
            if (!IsPathStrictlyInsideAppearanceDirectory(candidate))
                return;

            if (File.Exists(candidate) && !IsReparsePoint(candidate))
                File.Delete(candidate);
        }
        catch (Exception)
        {
            // Best-effort cleanup only.
        }
    }

    internal void CleanupUnusedFiles(string? activeFileName)
    {
        try
        {
            if (!Directory.Exists(AppearanceDirectory) || IsReparsePoint(AppearanceDirectory))
                return;

            foreach (var file in Directory.EnumerateFiles(AppearanceDirectory))
            {
                var name = Path.GetFileName(file);
                if (!name.StartsWith(ManagedFilePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (activeFileName is not null && string.Equals(name, activeFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!IsValidStoredFileName(name))
                    continue;

                if (IsPathStrictlyInsideAppearanceDirectory(file) && !IsReparsePoint(file))
                    TryDeleteFile(file);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup only.
        }
    }

    private bool IsPathStrictlyInsideAppearanceDirectory(string fullPath)
    {
        var rootWithSep = AppearanceDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? AppearanceDirectory
            : AppearanceDirectory + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedCanonicalExtension(string? ext) =>
        !string.IsNullOrEmpty(ext) &&
        AllowedExtensions.Any(allowed => string.Equals(allowed, ext, StringComparison.OrdinalIgnoreCase));

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // Best-effort cleanup only.
        }
    }

    private static byte[] ReadBoundedBytes(
        Stream stream,
        int maxBytes,
        out bool exceededLimit,
        CancellationToken cancellationToken)
    {
        exceededLimit = false;
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        var total = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingAllowed = (maxBytes + 1) - total;
            var toRead = Math.Min(chunk.Length, remainingAllowed);
            var read = stream.Read(chunk, 0, toRead);
            if (read <= 0)
                break;

            total += read;
            if (total > maxBytes)
            {
                exceededLimit = true;
                return [];
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static MainWindowBackgroundImageHeader InspectPng(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 24)
            return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

        var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4));
        if (chunkLength != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
            return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        return ValidateDimensions(width, height, ".png");
    }

    private static MainWindowBackgroundImageHeader InspectJpeg(ReadOnlySpan<byte> bytes)
    {
        var pos = 2;
        while (pos < bytes.Length)
        {
            while (pos < bytes.Length && bytes[pos] != 0xFF)
                pos++;

            if (pos >= bytes.Length)
                break;

            while (pos < bytes.Length && bytes[pos] == 0xFF)
                pos++;

            if (pos >= bytes.Length)
                break;

            var marker = bytes[pos++];
            if (marker is 0x00 or 0x01 or 0xD8 || (marker >= 0xD0 && marker <= 0xD7))
                continue;

            if (marker is 0xD9 or 0xDA)
                break;

            if (pos + 2 > bytes.Length)
                return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos, 2));
            if (segmentLength < 2 || pos + segmentLength > bytes.Length)
                return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

            if (IsJpegSofMarker(marker))
            {
                if (segmentLength < 7)
                    return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

                var height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos + 5, 2));
                return ValidateDimensions(width, height, ".jpg");
            }

            pos += segmentLength;
        }

        return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);
    }

    private static bool IsJpegSofMarker(byte marker) => marker is
        (>= 0xC0 and <= 0xC3) or
        (>= 0xC5 and <= 0xC7) or
        (>= 0xC9 and <= 0xCB) or
        (>= 0xCD and <= 0xCF);

    private static MainWindowBackgroundImageHeader InspectWebp(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 20)
            return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

        var chunkId = bytes.Slice(12, 4);
        if (chunkId.SequenceEqual("VP8 "u8))
        {
            if (bytes.Length < 30 || bytes[23] != 0x9D || bytes[24] != 0x01 || bytes[25] != 0x2A)
                return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

            var width = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF);
            var height = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF);
            return ValidateDimensions(width, height, ".webp");
        }

        if (chunkId.SequenceEqual("VP8L"u8))
        {
            if (bytes.Length < 25 || bytes[20] != 0x2F)
                return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

            var packed = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(21, 4));
            var width = (packed & 0x3FFF) + 1;
            var height = ((packed >> 14) & 0x3FFF) + 1;
            return ValidateDimensions(width, height, ".webp");
        }

        if (chunkId.SequenceEqual("VP8X"u8))
        {
            if (bytes.Length < 30)
                return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

            var width = (uint)(bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
            var height = (uint)(bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
            return ValidateDimensions(width, height, ".webp");
        }

        return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);
    }

    private static MainWindowBackgroundImageHeader InspectBmp(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 26)
            return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

        var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(14, 4));
        if (dibSize == 12)
        {
            var width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(18, 2));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(20, 2));
            return ValidateDimensions(width, height, ".bmp");
        }

        if (dibSize >= 40)
        {
            var rawWidth = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4));
            var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4));
            if (rawWidth <= 0 || rawHeight == 0 || rawHeight == int.MinValue)
                return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

            return ValidateDimensions((uint)rawWidth, (uint)Math.Abs(rawHeight), ".bmp");
        }

        return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);
    }

    private static MainWindowBackgroundImageHeader ValidateDimensions(uint width, uint height, string canonicalExtension)
    {
        if (width == 0 || height == 0)
            return FailedHeader(MainWindowBackgroundImageError.CorruptOrUnreadableImage);

        if (width > MaxImageDimension || height > MaxImageDimension)
            return FailedHeader(MainWindowBackgroundImageError.DimensionsOutOfRange);

        var pixels = (long)width * height;
        if (pixels > MaxImagePixels)
            return FailedHeader(MainWindowBackgroundImageError.DimensionsOutOfRange);

        return new MainWindowBackgroundImageHeader(
            IsValid: true,
            Error: MainWindowBackgroundImageError.None,
            Width: (int)width,
            Height: (int)height,
            CanonicalExtension: canonicalExtension);
    }

    private static MainWindowBackgroundImageHeader FailedHeader(MainWindowBackgroundImageError error)
        => new(false, error, 0, 0, string.Empty);

    private static MainWindowBackgroundImageImportResult FailedImport(MainWindowBackgroundImageError error)
        => new(false, error, FormatErrorMessage(error), null, null, 0, 0, 0);
}
