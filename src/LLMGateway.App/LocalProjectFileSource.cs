using System.Text;

namespace LLMGateway.App;

/// <summary>
/// Reads a registered project folder with bounded, read-only access. Directory
/// enumeration shows direct children only; callers expand subdirectories on demand.
/// </summary>
public sealed class LocalProjectFileSource : IProjectFileSource
{
    public const long MaxTextBytes = 256L * 1024;
    public const int MaxPreviewCharacters = 65_536;
    private const int TextWindowBytes = 24 * 1024;
    public const long MaxImageBytes = 20L * 1024 * 1024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUnicodeLe = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUnicodeBe = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    public Task<ProjectDirectorySnapshot> ReadDirectoryAsync(string rootPath, string relativeDirectory, CancellationToken cancellationToken) =>
        Task.Run(() => ReadDirectory(rootPath, relativeDirectory, cancellationToken), cancellationToken);

    public Task<ProjectFilePreview> ReadPreviewAsync(string rootPath, string relativePath, CancellationToken cancellationToken) =>
        Task.Run(() => ReadPreview(rootPath, relativePath, cancellationToken), cancellationToken);

    public Task<ProjectTextWindow> ReadTextWindowAsync(
        string rootPath, ProjectFilePreview preview, long position, bool backwards,
        CancellationToken cancellationToken) =>
        Task.Run(() => ReadTextWindow(rootPath, preview, position, backwards, cancellationToken), cancellationToken);

    private static ProjectTextWindow ReadTextWindow(
        string rootPath, ProjectFilePreview preview, long position, bool backwards, CancellationToken token)
    {
        var resolved = ProjectFileAccessPolicy.ResolveForRead(rootPath, preview.RelativePath);
        if (!resolved.Allowed || preview.Kind is not (ProjectFilePreviewKind.Text or ProjectFilePreviewKind.Markdown))
            throw new IOException("无法读取文本预览。");

        var path = resolved.FullPath!;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        CheckFileVersion();
        Span<byte> header = stackalloc byte[3];
        var headerLength = (int)Math.Min(length, header.Length);
        stream.ReadExactly(header[..headerLength]);
        var (encoding, bom) = DetectEncoding(header[..headerLength]);
        var utf16 = encoding != StrictUtf8;
        var littleEndian = encoding == StrictUnicodeLe;
        position = Math.Clamp(position, bom, length);
        var lower = backwards ? Math.Max(bom, position - TextWindowBytes) : position;
        var upper = backwards ? position : lower + Math.Min(length - lower, TextWindowBytes);
        var start = AlignForward(lower);
        var end = AlignForward(upper);

        token.ThrowIfCancellationRequested();
        var bytes = new byte[checked((int)(end - start))];
        stream.Position = start;
        stream.ReadExactly(bytes);
        CheckFileVersion();
        token.ThrowIfCancellationRequested();
        return new ProjectTextWindow(encoding.GetString(bytes), start, end, length, bom);

        void CheckFileVersion()
        {
            if (stream.Length != preview.Length || File.GetLastWriteTimeUtc(path) != preview.LastWriteTimeUtc)
                throw new IOException("文件已更改，请重新打开预览。");
        }

        long AlignForward(long offset)
        {
            if (offset == length || offset == bom) return offset;
            if (utf16)
            {
                offset += (offset - bom) & 1;
                if (length - offset < 2) return Math.Min(length, offset);
                var unit = ReadUnit(offset);
                if (unit is >= 0xDC00 and <= 0xDFFF) return offset + 2;
                return offset > bom && unit == '\n' && ReadUnit(offset - 2) == '\r' ? offset + 2 : offset;
            }
            var original = offset;
            stream.Position = offset;
            while (offset < length && (stream.ReadByte() & 0xC0) == 0x80)
            {
                offset++;
                if (offset - original > 3)
                    throw new DecoderFallbackException();
            }
            return offset > bom && offset < length && ReadUnit(offset) == '\n' && ReadUnit(offset - 1) == '\r'
                ? offset + 1 : offset;
        }

        int ReadUnit(long offset)
        {
            stream.Position = offset;
            var first = stream.ReadByte();
            if (!utf16) return first;
            var second = stream.ReadByte();
            return littleEndian ? first | (second << 8) : (first << 8) | second;
        }
    }

    private static (Encoding Encoding, int Bom) DetectEncoding(ReadOnlySpan<byte> header) => header switch
    {
        [0xEF, 0xBB, 0xBF, ..] => (StrictUtf8, 3),
        [0xFF, 0xFE, ..] => (StrictUnicodeLe, 2),
        [0xFE, 0xFF, ..] => (StrictUnicodeBe, 2),
        _ => (StrictUtf8, 0)
    };

    private static ProjectDirectorySnapshot ReadDirectory(string rootPath, string relativeDirectory, CancellationToken cancellationToken)
    {
        var normalizedDirectory = ProjectFileAccessPolicy.NormalizeRelativePath(relativeDirectory);
        var resolved = ProjectFileAccessPolicy.ResolveForEnumeration(rootPath, normalizedDirectory);
        if (!resolved.Allowed)
            return new ProjectDirectorySnapshot(normalizedDirectory, Array.Empty<ProjectFileEntry>(), false, resolved.Message);

        var target = resolved.FullPath!;
        if (!Directory.Exists(target))
            return new ProjectDirectorySnapshot(normalizedDirectory, Array.Empty<ProjectFileEntry>(), false,
                "目录不存在或不可访问，可能已被移动或删除。");

        var entries = new List<ProjectFileEntry>();
        try
        {
            foreach (var info in new DirectoryInfo(target).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = ProjectFileAccessPolicy.NormalizeRelativePath(
                    Path.Combine(normalizedDirectory, info.Name));
                entries.Add(Describe(info, relativePath));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            return new ProjectDirectorySnapshot(normalizedDirectory, Sort(entries), false,
                "读取目录时发生错误：" + exception.Message);
        }

        var sorted = Sort(entries);
        cancellationToken.ThrowIfCancellationRequested();
        return new ProjectDirectorySnapshot(normalizedDirectory, sorted, false, null);
    }

    private static ProjectFileEntry Describe(FileSystemInfo info, string relativePath)
    {
        try
        {
            var attributes = info.Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0 || !string.IsNullOrEmpty(info.LinkTarget))
                return new ProjectFileEntry(relativePath, info.Name, ProjectFileEntryKind.Link, null, null,
                    "链接或重解析点，暂不支持展开或打开。");

            if ((attributes & FileAttributes.Directory) != 0)
                return new ProjectFileEntry(relativePath, info.Name, ProjectFileEntryKind.Directory, null,
                    SafeWriteTime(info), null);

            long? length = info is FileInfo file ? file.Length : null;
            return new ProjectFileEntry(relativePath, info.Name, ProjectFileEntryKind.File, length,
                SafeWriteTime(info), null);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            return new ProjectFileEntry(relativePath, info.Name, ProjectFileEntryKind.Unavailable, null, null,
                "条目不可访问：" + exception.Message);
        }
    }

    private static DateTimeOffset? SafeWriteTime(FileSystemInfo info)
    {
        try
        {
            return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            return null;
        }
    }

    private static IReadOnlyList<ProjectFileEntry> Sort(IEnumerable<ProjectFileEntry> entries) =>
        entries
            .OrderBy(entry => entry.Kind == ProjectFileEntryKind.Directory ? 0 : 1)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();

    private static ProjectFilePreview ReadPreview(string rootPath, string relativePath, CancellationToken cancellationToken)
    {
        var normalizedPath = ProjectFileAccessPolicy.NormalizeRelativePath(relativePath);
        var resolved = ProjectFileAccessPolicy.ResolveForRead(rootPath, normalizedPath);
        if (!resolved.Allowed)
            return Metadata(normalizedPath, null, null, false, resolved.Message);

        var target = resolved.FullPath!;
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(target);
        }
        catch (FileNotFoundException)
        {
            return Metadata(normalizedPath, null, null, false, "文件不存在，可能已被移动或删除。");
        }
        catch (DirectoryNotFoundException)
        {
            return Metadata(normalizedPath, null, null, false, "文件不存在，可能已被移动或删除。");
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            return Metadata(normalizedPath, null, null, false, "文件不可访问：" + exception.Message);
        }

        var fileInfo = new FileInfo(target);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return Metadata(normalizedPath, null, null, false, "该条目不是可直接读取的普通文件。");

        var name = fileInfo.Name;
        if (ProjectFileAccessPolicy.IsMarkdownFile(name))
            return ReadTextPreview(normalizedPath, target, ProjectFilePreviewKind.Markdown, cancellationToken);
        if (ProjectFileAccessPolicy.IsTextFile(name))
            return ReadTextPreview(normalizedPath, target, ProjectFilePreviewKind.Text, cancellationToken);
        if (ProjectFileAccessPolicy.IsImageFile(name))
            return ReadImagePreview(normalizedPath, fileInfo, cancellationToken);

        return Metadata(normalizedPath, fileInfo.Length, SafeWriteTime(fileInfo), false,
            "该文件类型暂不支持内置预览，可使用系统默认应用打开。");
    }

    private static ProjectFilePreview ReadTextPreview(
        string relativePath,
        string fullPath,
        ProjectFilePreviewKind kind,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(fullPath);
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxTextBytes + 1];
            var read = 0;
            while (read < buffer.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = stream.Read(buffer, read, buffer.Length - read);
                if (chunk == 0) break;
                read += chunk;
            }

            var truncated = read > MaxTextBytes;
            if (truncated) read = (int)MaxTextBytes;
            var decoded = DecodeText(buffer, read, truncated);
            if (decoded is null)
                return Metadata(relativePath, info.Length, SafeWriteTime(info), false,
                    "文件编码或格式暂不支持内置预览，可使用系统默认应用打开。");

            var text = TrimToCharacterLimit(decoded);
            var characterTruncated = text.Length != decoded.Length;
            var warning = truncated || characterTruncated
                ? $"内容超过预览上限（{MaxPreviewCharacters:N0} 字符），仅显示开头部分。"
                : null;
            return new ProjectFilePreview(relativePath, kind, text, null, info.Length, SafeWriteTime(info),
                truncated || characterTruncated, warning);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            return Metadata(relativePath, null, null, false, "读取文件失败：" + exception.Message);
        }
    }

    private static string? DecodeText(byte[] buffer, int length, bool truncated)
    {
        if (length == 0) return string.Empty;
        try
        {
            var (encoding, bom) = DetectEncoding(buffer.AsSpan(0, length));
            if (bom == 0 && Array.IndexOf(buffer, (byte)0, 0, Math.Min(length, 512)) >= 0)
                return null;
            if (!truncated) return encoding.GetString(buffer, bom, length - bom);
            var decoder = encoding.GetDecoder();
            var chars = new char[encoding.GetMaxCharCount(length - bom)];
            var count = decoder.GetChars(buffer.AsSpan(bom, length - bom), chars, flush: false);
            return new string(chars, 0, count);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string TrimToCharacterLimit(string text)
    {
        if (text.Length <= MaxPreviewCharacters) return text;
        var length = MaxPreviewCharacters;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }

    private static ProjectFilePreview ReadImagePreview(string relativePath, FileInfo info, CancellationToken cancellationToken)
    {
        try
        {
            if (info.Length > MaxImageBytes)
                return Metadata(relativePath, info.Length, SafeWriteTime(info), false,
                    $"图片超过 {MaxImageBytes / (1024 * 1024)} MiB，未加载内置预览。");

            cancellationToken.ThrowIfCancellationRequested();
            var bytes = File.ReadAllBytes(info.FullName);
            return new ProjectFilePreview(relativePath, ProjectFilePreviewKind.Image, null, bytes,
                info.Length, SafeWriteTime(info), false, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            return Metadata(relativePath, null, null, false, "读取图片失败：" + exception.Message);
        }
    }

    private static ProjectFilePreview Metadata(
        string relativePath,
        long? length,
        DateTimeOffset? lastWriteTimeUtc,
        bool truncated,
        string? warning) =>
        new(relativePath, ProjectFilePreviewKind.Metadata, null, null, length, lastWriteTimeUtc, truncated, warning);

    private static bool IsRecoverable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or
        NotSupportedException or PathTooLongException or ArgumentException;
}
