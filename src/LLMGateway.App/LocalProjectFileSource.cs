using System.Text;

namespace LLMGateway.App;

/// <summary>
/// Reads a registered project folder with bounded, read-only access. Directory
/// enumeration shows direct children only; callers expand subdirectories on demand.
/// </summary>
public sealed class LocalProjectFileSource : IProjectFileSource
{
    public const int MaxEntriesPerSnapshot = 10_000;
    public const long MaxTextBytes = 256L * 1024;
    public const int MaxPreviewCharacters = 65_536;
    public const long MaxImageBytes = 20L * 1024 * 1024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUnicodeLe = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictUnicodeBe = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    public Task<ProjectDirectorySnapshot> ReadDirectoryAsync(string rootPath, string relativeDirectory, CancellationToken cancellationToken) =>
        Task.Run(() => ReadDirectory(rootPath, relativeDirectory, cancellationToken), cancellationToken);

    public Task<ProjectFilePreview> ReadPreviewAsync(string rootPath, string relativePath, CancellationToken cancellationToken) =>
        Task.Run(() => ReadPreview(rootPath, relativePath, cancellationToken), cancellationToken);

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
                if (entries.Count >= MaxEntriesPerSnapshot)
                    break;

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

        var truncated = entries.Count >= MaxEntriesPerSnapshot;
        var warning = truncated
            ? $"目录条目超过 {MaxEntriesPerSnapshot} 项，当前仅显示部分内容。"
            : null;
        return new ProjectDirectorySnapshot(normalizedDirectory, Sort(entries), truncated, warning);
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
            if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                return StrictUtf8.GetString(buffer, 3, length - 3);
            if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
                return StrictUnicodeLe.GetString(buffer, 2, length - 2);
            if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
                return StrictUnicodeBe.GetString(buffer, 2, length - 2);
            if (Array.IndexOf(buffer, (byte)0, 0, Math.Min(length, 512)) >= 0)
                return null;
            return StrictUtf8.GetString(buffer, 0, length);
        }
        catch (DecoderFallbackException)
        {
            // A preview cut inside a multi-byte character is expected when the file is
            // truncated; retry without the trailing partial sequence.
            if (truncated)
            {
                for (var trim = 1; trim <= 3 && length - trim > 0; trim++)
                {
                    try
                    {
                        return StrictUtf8.GetString(buffer, 0, length - trim);
                    }
                    catch (DecoderFallbackException)
                    {
                    }
                }
            }
            return null;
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
