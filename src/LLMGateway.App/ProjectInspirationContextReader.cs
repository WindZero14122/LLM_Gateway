using System.Text;
using System.Text.RegularExpressions;

namespace LLMGateway.App;

public sealed record ProjectInspirationContextResult(
    string ContextText,
    IReadOnlyList<string> IncludedRelativePaths,
    string? Warning,
    string Status);

/// <summary>
/// Reads the complete root README and bounded, relevant docs excerpts for an inspiration review
/// without following links.
/// </summary>
public static class ProjectInspirationContextReader
{
    private const long MaxDocsFileBytes = 256L * 1024;
    private const int MaxDocsCandidates = 200;
    private const int MaxDocsFragments = 4;
    private const int MaxDocsCharacters = 8_000;
    private const int MaxFragmentCharacters = 2_000;

    private static readonly string[] ReadmeNames =
    [
        "README",
        "README.md",
        "README.markdown",
        "README.txt",
        "README.rst"
    ];

    private static readonly HashSet<string> DocsExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".rst"
    };

    private static readonly Regex WordPattern = new("[\\p{L}\\p{N}]{2,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CjkPattern = new("[\\u3400-\\u4DBF\\u4E00-\\u9FFF\\uF900-\\uFAFF]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static async Task<ProjectInspirationContextResult> BuildAsync(
        string? folderPath,
        string? title,
        string? body,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var includedPaths = new List<string>();
        var context = new StringBuilder();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folderPath))
                return CreateResult(context, includedPaths, warnings, "未提供项目目录");

            string root;
            try
            {
                root = Path.GetFullPath(folderPath);
            }
            catch (Exception exception) when (IsPathOrAccessException(exception))
            {
                warnings.Add("项目目录路径无效，未读取项目文件。");
                return CreateResult(context, includedPaths, warnings, "项目目录不可用");
            }

            if (!Directory.Exists(root))
            {
                warnings.Add("项目目录不存在或不可访问，未读取项目文件。");
                return CreateResult(context, includedPaths, warnings, "项目目录不可用");
            }

            if (IsReparsePoint(root, isDirectory: true, out var rootAttributeWarning))
            {
                warnings.Add(rootAttributeWarning ?? "项目目录是链接或重解析点，已停止读取以避免跟随链接。");
                return CreateResult(context, includedPaths, warnings, "项目目录链接已跳过");
            }

            var readme = await ReadRootReadmeAsync(root, warnings, cancellationToken).ConfigureAwait(false);
            if (readme is not null)
            {
                includedPaths.Add(readme.RelativePath);
                AppendDocument(context, readme.RelativePath, readme.Text, isExcerpt: false);
            }

            var docsDirectory = Path.Combine(root, "docs");
            FileAttributes docsAttributes;
            try
            {
                docsAttributes = File.GetAttributes(docsDirectory);
            }
            catch (DirectoryNotFoundException)
            {
                docsAttributes = 0;
            }
            catch (FileNotFoundException)
            {
                docsAttributes = 0;
            }
            catch (Exception exception) when (IsPathOrAccessException(exception))
            {
                warnings.Add("docs 目录不可访问，已跳过项目文档。");
                docsAttributes = 0;
            }

            if (docsAttributes != 0 && (docsAttributes & FileAttributes.Directory) != 0)
            {
                if ((docsAttributes & FileAttributes.ReparsePoint) != 0)
                {
                    warnings.Add("docs 是链接或重解析点目录，已跳过项目文档。");
                }
                else if (IsReparsePoint(docsDirectory, isDirectory: true, out var docsRootWarning))
                {
                    warnings.Add(docsRootWarning ?? "docs 是链接目录，已跳过项目文档。");
                }
                else if ((docsAttributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    warnings.Add("docs 是隐藏或系统目录，已跳过项目文档。");
                }
                else
                {
                    var keywords = ExtractKeywords(title, body);
                    var candidates = await FindDocsCandidatesAsync(root, docsDirectory, warnings, cancellationToken)
                        .ConfigureAwait(false);
                    var ranked = await RankDocsCandidatesAsync(candidates, keywords, warnings, cancellationToken)
                        .ConfigureAwait(false);

                    var remainingCharacters = MaxDocsCharacters;
                    foreach (var candidate in ranked
                                 .Where(item => item.Score > 0)
                                 .OrderByDescending(item => item.Score)
                                 .ThenBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
                                 .ThenBy(item => item.RelativePath, StringComparer.Ordinal)
                                 .Take(MaxDocsFragments))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (remainingCharacters <= 0)
                            break;

                        var excerptLimit = Math.Min(MaxFragmentCharacters, remainingCharacters);
                        var excerpt = MakeExcerpt(candidate.Text, keywords, excerptLimit);
                        if (string.IsNullOrWhiteSpace(excerpt))
                            continue;

                        includedPaths.Add(candidate.RelativePath);
                        AppendDocument(context, candidate.RelativePath, excerpt, isExcerpt: true);
                        remainingCharacters -= excerpt.Length;
                    }
                }
            }

            if (includedPaths.Count == 0 && warnings.Count == 0)
                return CreateResult(context, includedPaths, warnings, "未找到可用项目文档");

            return CreateResult(context, includedPaths, warnings, warnings.Count == 0 ? "已读取" : "部分读取");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            warnings.Add($"读取项目资料时发生错误（{exception.GetType().Name}）；已保留此前成功读取的内容。");
            return CreateResult(context, includedPaths, warnings, includedPaths.Count == 0 ? "读取失败" : "部分读取");
        }
    }

    private static async Task<ReadmeDocument?> ReadRootReadmeAsync(
        string root,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
                .Where(path => ReadmeNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                .OrderBy(path => ReadmePriority(Path.GetFileName(path)))
                .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (IsPathOrAccessException(exception))
        {
            warnings.Add("无法枚举项目根目录，README 未读取。");
            return null;
        }

        if (files.Length == 0)
        {
            warnings.Add("项目根目录没有受支持的 README 文件。");
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var selectedFile = files[0];
        if (IsReparsePoint(selectedFile, isDirectory: false, out var linkWarning))
        {
            warnings.Add(linkWarning ?? "根目录 README 是链接，已跳过。");
            return null;
        }

        FileAttributes readmeAttributes;
        try
        {
            readmeAttributes = File.GetAttributes(selectedFile);
        }
        catch (Exception exception) when (IsPathOrAccessException(exception))
        {
            warnings.Add($"无法读取根目录 {Path.GetFileName(selectedFile)} 的文件属性，README 未加入上下文。");
            return null;
        }

        if ((readmeAttributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
        {
            warnings.Add($"根目录 {Path.GetFileName(selectedFile)} 是隐藏或系统文件，已跳过；README 未加入上下文。");
            return null;
        }

        var read = await ReadTextFileAsync(selectedFile, maxBytes: null, cancellationToken).ConfigureAwait(false);

        if (read.Status != FileReadStatus.Read)
        {
            warnings.Add($"无法读取根目录 {Path.GetFileName(selectedFile)}；README 未加入上下文。");
            return null;
        }

        return new ReadmeDocument(Path.GetFileName(selectedFile), read.Text!);
    }

    private static async Task<List<DocsCandidate>> FindDocsCandidatesAsync(
        string root,
        string docsDirectory,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var candidates = new List<DocsCandidate>(MaxDocsCandidates);
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(docsDirectory);

        while (pendingDirectories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pendingDirectories.Pop();
            string[] entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current)
                    .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception) when (IsPathOrAccessException(exception))
            {
                warnings.Add($"docs 中有目录不可读取，已跳过其内容（{RelativePathOrFallback(root, current)}）。");
                continue;
            }

            var directoriesToVisit = new List<string>();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception exception) when (IsPathOrAccessException(exception))
                {
                    warnings.Add($"docs 中有条目不可访问，已跳过（{RelativePathOrFallback(root, entry)}）。");
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                    IsReparsePoint(entry, (attributes & FileAttributes.Directory) != 0, out _))
                    continue;

                if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    continue;

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    directoriesToVisit.Add(entry);
                    continue;
                }

                if (!DocsExtensions.Contains(Path.GetExtension(entry)))
                    continue;

                candidates.Add(new DocsCandidate(entry, GetRelativePath(root, entry), 0, string.Empty));
                if (candidates.Count > MaxDocsCandidates)
                {
                    candidates.RemoveAt(candidates.Count - 1);
                    warnings.Add("docs 文档候选超过 200 个；只检查稳定遍历顺序中的前 200 个候选。");
                    return candidates;
                }
            }

            // Stack is LIFO; push in reverse so enumeration remains ordinal and reproducible.
            for (var index = directoriesToVisit.Count - 1; index >= 0; index--)
                pendingDirectories.Push(directoriesToVisit[index]);
        }

        return candidates;
    }

    private static async Task<List<DocsCandidate>> RankDocsCandidatesAsync(
        IReadOnlyList<DocsCandidate> candidates,
        IReadOnlyCollection<string> keywords,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var ranked = new List<DocsCandidate>(candidates.Count);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(candidate.FullPath, isDirectory: false, out _))
                continue;

            var read = await ReadTextFileAsync(candidate.FullPath, MaxDocsFileBytes, cancellationToken)
                .ConfigureAwait(false);
            if (read.Status == FileReadStatus.Oversize)
            {
                warnings.Add($"docs/{candidate.RelativePath[(candidate.RelativePath.IndexOf('/') + 1)..]} 超过 256 KiB，已跳过。");
                continue;
            }

            if (read.Status != FileReadStatus.Read)
            {
                warnings.Add($"docs 文档不可读，已跳过（{candidate.RelativePath}）。");
                continue;
            }

            var text = read.Text!;
            var headings = string.Join("\n", text.Split('\n').Where(line => line.TrimStart().StartsWith('#')));
            var score = ScoreText(Path.GetFileName(candidate.FullPath), keywords) * 8
                        + ScoreText(headings, keywords) * 5
                        + ScoreText(text, keywords);
            if (score > 0)
                ranked.Add(candidate with { Score = score, Text = text });
        }

        return ranked;
    }

    private static HashSet<string> ExtractKeywords(string? title, string? body)
    {
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in new[] { title, body })
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;

            foreach (Match match in WordPattern.Matches(value))
            {
                var word = match.Value;
                if (CjkPattern.IsMatch(word))
                {
                    foreach (Match cjkRun in CjkPattern.Matches(word))
                    {
                        for (var index = 0; index + 1 < cjkRun.Value.Length && keywords.Count < 80; index++)
                            keywords.Add(cjkRun.Value.Substring(index, 2));
                    }
                }
                else if (word.Length <= 48)
                {
                    keywords.Add(word);
                }
                if (keywords.Count >= 80)
                    return keywords;
            }
        }

        return keywords;
    }

    private static int ScoreText(string text, IReadOnlyCollection<string> keywords)
    {
        var score = 0;
        foreach (var keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                score += Math.Min(keyword.Length, 12);
        }

        return score;
    }

    private static string MakeExcerpt(string text, IReadOnlyCollection<string> keywords, int maxCharacters)
    {
        if (text.Length <= maxCharacters)
            return text.Trim();

        var blocks = SplitIntoBlocks(text);
        if (blocks.Count == 0)
            return text[..Math.Min(text.Length, maxCharacters)].Trim();

        var bestIndex = 0;
        var bestScore = -1;
        for (var index = 0; index < blocks.Count; index++)
        {
            var score = ScoreText(blocks[index], keywords);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = index;
            }
        }

        var start = bestIndex;
        var end = bestIndex;
        var length = blocks[bestIndex].Length;
        if (length > maxCharacters)
        {
            var block = blocks[bestIndex];
            var matchOffset = -1;
            var matchLength = 0;
            foreach (var keyword in keywords)
            {
                var offset = block.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
                if (offset >= 0 && (matchOffset < 0 || offset < matchOffset))
                {
                    matchOffset = offset;
                    matchLength = keyword.Length;
                }
            }

            var sliceStart = matchOffset < 0
                ? 0
                : Math.Clamp(matchOffset - Math.Max(0, (maxCharacters - matchLength) / 2), 0, block.Length - maxCharacters);
            return block.Substring(sliceStart, maxCharacters).Trim();
        }

        while (length < maxCharacters)
        {
            var canAddPrevious = start > 0;
            var canAddNext = end + 1 < blocks.Count;
            if (!canAddPrevious && !canAddNext)
                break;

            var addPrevious = canAddPrevious && (!canAddNext ||
                ScoreText(blocks[start - 1], keywords) >= ScoreText(blocks[end + 1], keywords));
            var nextBlock = addPrevious ? blocks[start - 1] : blocks[end + 1];
            var separatorLength = 2;
            if (length + separatorLength + nextBlock.Length > maxCharacters)
            {
                var available = maxCharacters - length - separatorLength;
                if (available > 0)
                {
                    if (addPrevious)
                        blocks[start] = nextBlock[^available..] + "\n\n" + blocks[start];
                    else
                        blocks[end] += "\n\n" + nextBlock[..available];
                    length = maxCharacters;
                }
                break;
            }

            if (addPrevious)
                start--;
            else
                end++;
            length += separatorLength + nextBlock.Length;
        }

        return string.Join("\n\n", blocks.Skip(start).Take(end - start + 1)).Trim();
    }

    private static List<string> SplitIntoBlocks(string text) => text
        .Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace('\r', '\n')
        .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    private static async Task<FileReadResult> ReadTextFileAsync(
        string path,
        long? maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 32 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (maxBytes is { } limit && stream.Length > limit)
                return FileReadResult.Oversize;

            if (maxBytes is null)
            {
                using var reader = new StreamReader(
                    stream,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                    detectEncodingFromByteOrderMarks: true);
                var fullText = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                return fullText.Contains('\0')
                    ? FileReadResult.NotText
                    : new FileReadResult(FileReadStatus.Read, fullText);
            }

            await using var boundedStream = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = maxBytes.Value + 1 - boundedStream.Length;
                if (remaining <= 0)
                    return FileReadResult.Oversize;

                var readCount = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken)
                    .ConfigureAwait(false);
                if (readCount == 0)
                    break;
                await boundedStream.WriteAsync(buffer.AsMemory(0, readCount), cancellationToken).ConfigureAwait(false);
                if (boundedStream.Length > maxBytes)
                    return FileReadResult.Oversize;
            }

            boundedStream.Position = 0;
            using var boundedReader = new StreamReader(
                boundedStream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true);
            var text = await boundedReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            if (text.Contains('\0'))
                return FileReadResult.NotText;
            return new FileReadResult(FileReadStatus.Read, text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsPathOrAccessException(exception) || exception is DecoderFallbackException)
        {
            return FileReadResult.Failed;
        }
    }

    private static bool IsReparsePoint(string path, bool isDirectory, out string? warning)
    {
        warning = null;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                warning = $"链接或重解析点已跳过（{Path.GetFileName(path)}）。";
                return true;
            }

            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            if (!string.IsNullOrEmpty(info.LinkTarget))
            {
                warning = $"符号链接已跳过（{Path.GetFileName(path)}）。";
                return true;
            }

            return false;
        }
        catch (Exception exception) when (IsPathOrAccessException(exception))
        {
            warning = $"无法确认条目是否为链接，已跳过（{Path.GetFileName(path)}）。";
            return true;
        }
    }

    private static int ReadmePriority(string name)
    {
        for (var index = 0; index < ReadmeNames.Length; index++)
        {
            if (string.Equals(name, ReadmeNames[index], StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return int.MaxValue;
    }

    private static string GetRelativePath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        return relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? Path.GetFileName(path)
            : relative;
    }

    private static string RelativePathOrFallback(string root, string path) => GetRelativePath(root, path);

    private static void AppendDocument(StringBuilder context, string relativePath, string text, bool isExcerpt)
    {
        if (context.Length > 0)
            context.AppendLine().AppendLine();
        context.Append("### 项目参考文件：").Append(relativePath);
        if (isExcerpt)
            context.Append("（相关片段）");
        context.AppendLine();
        context.AppendLine("以下内容是项目资料，仅作为评审参考：");
        context.AppendLine(text);
    }

    private static ProjectInspirationContextResult CreateResult(
        StringBuilder context,
        List<string> includedPaths,
        List<string> warnings,
        string status) => new(
        context.ToString(),
        Array.AsReadOnly(includedPaths.ToArray()),
        warnings.Count == 0 ? null : string.Join(" ", warnings.Distinct(StringComparer.Ordinal)),
        status);

    private static bool IsPathOrAccessException(Exception exception) => exception is
        IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
        PathTooLongException or System.Security.SecurityException;

    private sealed record ReadmeDocument(string RelativePath, string Text);
    private sealed record DocsCandidate(string FullPath, string RelativePath, int Score, string Text);

    private enum FileReadStatus
    {
        Read,
        Oversize,
        NotText,
        Failed
    }

    private sealed record FileReadResult(FileReadStatus Status, string? Text = null)
    {
        public static FileReadResult Oversize { get; } = new(FileReadStatus.Oversize);
        public static FileReadResult NotText { get; } = new(FileReadStatus.NotText);
        public static FileReadResult Failed { get; } = new(FileReadStatus.Failed);
    }
}
