using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.App;

public sealed record ProjectFileEntry(
    string RelativePath,
    string Name,
    ProjectFileEntryKind Kind,
    long? Length,
    DateTimeOffset? LastWriteTimeUtc,
    string? Status);

public enum ProjectFileEntryKind
{
    Directory,
    File,
    Link,
    Unavailable,
    /// <summary>Synthetic node used by the tree to request another batch.</summary>
    LoadMore
}

public enum ProjectFilePreviewKind
{
    Text,
    Markdown,
    Image,
    Metadata
}

public sealed record ProjectDirectorySnapshot(
    string RelativeDirectory,
    IReadOnlyList<ProjectFileEntry> Entries,
    bool EnumerationTruncated,
    string? Warning);

public sealed record ProjectFilePreview(
    string RelativePath,
    ProjectFilePreviewKind Kind,
    string? Text,
    byte[]? ImageBytes,
    long? Length,
    DateTimeOffset? LastWriteTimeUtc,
    bool Truncated,
    string? Warning);

public interface IProjectFileSource
{
    Task<ProjectDirectorySnapshot> ReadDirectoryAsync(
        string rootPath,
        string relativeDirectory,
        CancellationToken cancellationToken);

    Task<ProjectFilePreview> ReadPreviewAsync(
        string rootPath,
        string relativePath,
        CancellationToken cancellationToken);
}

public sealed record ProjectScopeSwitchResult(
    bool Succeeded,
    string? Message = null,
    bool RevealInspirationPage = false);

public sealed record ProjectSelectionApplication(
    bool Succeeded,
    string? Message = null,
    bool RevealInspirationPage = false)
{
    public static ProjectSelectionApplication Applied() => new(true);

    public static ProjectSelectionApplication Rejected(string? message, bool revealInspirationPage = false) =>
        new(false, message, revealInspirationPage);
}

public sealed class ProjectSelectionCoordinator
{
    private readonly Func<string, Task<ProjectScopeSwitchResult>> _switchScope;
    private readonly Action<string> _applyScope;
    private readonly Func<string, Task<string?>> _persistSelection;

    public ProjectSelectionCoordinator(
        Func<string, Task<ProjectScopeSwitchResult>> switchScope,
        Action<string> applyScope,
        Func<string, Task<string?>> persistSelection)
    {
        _switchScope = switchScope ?? throw new ArgumentNullException(nameof(switchScope));
        _applyScope = applyScope ?? throw new ArgumentNullException(nameof(applyScope));
        _persistSelection = persistSelection ?? throw new ArgumentNullException(nameof(persistSelection));
    }

    /// <summary>
    /// Applies a project scope in the fixed order required by the sidebar: validate the
    /// switch first, apply the resulting scope everywhere, then persist the selection.
    /// The application step runs only when the scope switch succeeds; a persistence
    /// failure is reported but never rolls back the applied scope.
    /// </summary>
    public async Task<ProjectSelectionApplication> ApplyAsync(string scopeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        // Stay on the caller's context: the apply/persist callbacks touch UI state.
        var switchResult = await _switchScope(scopeId);
        if (!switchResult.Succeeded)
            return ProjectSelectionApplication.Rejected(switchResult.Message, switchResult.RevealInspirationPage);

        _applyScope(scopeId);

        try
        {
            var persistError = await _persistSelection(scopeId);
            if (!string.IsNullOrWhiteSpace(persistError))
                return new ProjectSelectionApplication(true, persistError);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ProjectSelectionApplication(true, "当前项目已切换，上次选择未保存：" + exception.Message);
        }

        return ProjectSelectionApplication.Applied();
    }
}

public enum SidebarTab
{
    Inspiration = 0,
    Files = 1,
    Cost = 2
}

public enum ProjectFileAccessDenial
{
    None,
    InvalidRoot,
    InvalidRelativePath,
    OutsideRoot,
    LinkOrReparsePoint,
    NotFound,
    AccessDenied,
    Unsupported
}

public sealed record ProjectFileAccessResult(
    bool Allowed,
    string? FullPath,
    ProjectFileAccessDenial Denial,
    string? Message)
{
    public static ProjectFileAccessResult Allow(string fullPath) =>
        new(true, fullPath, ProjectFileAccessDenial.None, null);

    public static ProjectFileAccessResult Deny(ProjectFileAccessDenial denial, string message) =>
        new(false, null, denial, message);
}

public static class ProjectFileAccessPolicy
{
    private static readonly HashSet<string> TextExtensions = BuildExtensions(
        ".txt", ".md", ".markdown", ".json", ".jsonc", ".xml", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf",
        ".cs", ".csproj", ".props", ".targets", ".sln", ".slnx", ".fs", ".fsx", ".vb", ".java", ".kt", ".kts",
        ".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs", ".vue", ".svelte", ".html", ".htm", ".css", ".scss", ".less",
        ".py", ".rb", ".php", ".go", ".rs", ".swift", ".m", ".mm", ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp",
        ".gradle", ".groovy", ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".bat", ".cmd", ".sql", ".graphql", ".gql",
        ".csv", ".tsv", ".log", ".gitignore", ".gitattributes", ".editorconfig");

    private static readonly HashSet<string> ImageExtensions = BuildExtensions(
        ".png", ".jpg", ".jpeg", ".bmp", ".gif");

    private static readonly HashSet<string> OpenableExtensions = BuildExtensions(
        ".txt", ".md", ".markdown", ".json", ".jsonc", ".xml", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf",
        ".cs", ".csproj", ".props", ".targets", ".sln", ".slnx", ".fs", ".fsx", ".vb", ".java", ".kt", ".kts",
        ".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs", ".vue", ".svelte", ".html", ".htm", ".css", ".scss", ".less",
        ".py", ".rb", ".php", ".go", ".rs", ".swift", ".m", ".mm", ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp",
        ".gradle", ".groovy", ".sql", ".graphql", ".gql", ".csv", ".tsv", ".log",
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".zip", ".7z", ".rar", ".tar", ".gz");

    private static readonly HashSet<string> BlockedExtensions = BuildExtensions(
        ".exe", ".com", ".scr", ".msi", ".msix", ".appx", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".hta", ".cpl", ".dll", ".sys", ".lnk", ".url", ".reg", ".pif",
        ".py", ".pyw", ".pyc", ".rb", ".php", ".fsx", ".kts", ".mjs", ".cjs", ".groovy", ".sh", ".bash", ".zsh");

    public static ProjectFileAccessResult ResolveProbe(
        string? rootPath,
        string relativePath,
        bool followReparsePoints)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
            return ProjectFileAccessResult.Deny(ProjectFileAccessDenial.InvalidRoot, "项目目录未绑定。");
        if (!Directory.Exists(rootPath))
            return ProjectFileAccessResult.Deny(ProjectFileAccessDenial.NotFound, "项目目录不存在或不可访问。");

        string root;
        try
        {
            // TrimEndingDirectorySeparator preserves drive and UNC roots. Trimming
            // E:\ to E: would resolve against that drive's current working directory.
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        }
        catch (Exception exception) when (IsPathOrAccessException(exception))
        {
            return ProjectFileAccessResult.Deny(ProjectFileAccessDenial.InvalidRoot, "项目目录路径无效。");
        }

        var validation = ValidateRelative(root, relativePath);
        if (!validation.Allowed) return validation;
        var target = validation.FullPath!;

        if (!followReparsePoints)
        {
            var loop = FindReparsePoint(root, target);
            if (loop is not null)
                return ProjectFileAccessResult.Deny(ProjectFileAccessDenial.LinkOrReparsePoint, loop);
        }

        return ProjectFileAccessResult.Allow(target);
    }

    public static ProjectFileAccessResult ResolveForRead(string? rootPath, string relativePath) =>
        ResolveProbe(rootPath, relativePath, followReparsePoints: false);

    public static ProjectFileAccessResult ResolveForEnumeration(string? rootPath, string relativeDirectory) =>
        ResolveProbe(rootPath, relativeDirectory, followReparsePoints: false);

    public static bool IsTextFile(string name) => TextExtensions.Contains(Path.GetExtension(name));

    public static bool IsMarkdownFile(string name)
    {
        var extension = Path.GetExtension(name);
        return extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsImageFile(string name) => ImageExtensions.Contains(Path.GetExtension(name));

    public static bool IsExecutableFile(string name)
    {
        var extension = Path.GetExtension(name);
        return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanOpenExternally(string name)
    {
        var extension = Path.GetExtension(name);
        if (string.IsNullOrEmpty(extension)) return false;
        return OpenableExtensions.Contains(extension) && !BlockedExtensions.Contains(extension);
    }

    private static ProjectFileAccessResult ValidateRelative(string root, string relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
            return ProjectFileAccessResult.Deny(ProjectFileAccessDenial.InvalidRelativePath, "只允许使用项目内相对路径。");

        var combined = normalized.Length == 0 ? root : Path.Combine(root, normalized);
        string target;
        try
        {
            target = Path.GetFullPath(combined);
        }
        catch (Exception exception) when (IsPathOrAccessException(exception))
        {
            return ProjectFileAccessResult.Deny(ProjectFileAccessDenial.InvalidRelativePath, "路径无效。");
        }

        if (!IsWithinRoot(root, target))
            return ProjectFileAccessResult.Deny(ProjectFileAccessDenial.OutsideRoot, "路径超出项目目录。");
        return ProjectFileAccessResult.Allow(target);
    }

    private static bool IsWithinRoot(string root, string target)
    {
        if (string.Equals(root, target, PathComparison)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return target.StartsWith(prefix, PathComparison);
    }

    private static string? FindReparsePoint(string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        if (relative == "." || relative.Length == 0) return null;
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return $"链接或重解析点已跳过（{part}）。";
                FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                    ? new DirectoryInfo(current)
                    : new FileInfo(current);
                if (!string.IsNullOrEmpty(info.LinkTarget))
                    return $"符号链接已跳过（{part}）。";
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception exception) when (IsPathOrAccessException(exception))
            {
                return $"无法确认条目是否为链接，已跳过（{part}）。";
            }
        }
        return null;
    }

    private static HashSet<string> BuildExtensions(params string[] extensions) =>
        new(extensions, StringComparer.OrdinalIgnoreCase);

    private static bool IsPathOrAccessException(Exception exception) =>
        exception is ArgumentException or NotSupportedException or PathTooLongException or
        UnauthorizedAccessException or IOException or System.Security.SecurityException;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string NormalizeRelativePath(string relativePath) =>
        (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
}
