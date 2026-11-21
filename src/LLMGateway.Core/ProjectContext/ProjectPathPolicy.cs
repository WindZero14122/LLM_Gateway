namespace LLMGateway.Core.ProjectContext;

public enum ProjectPathAccessDenial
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

public sealed record ProjectPathAccessResult(
    bool Allowed,
    string? FullPath,
    ProjectPathAccessDenial Denial,
    string? Message)
{
    public static ProjectPathAccessResult Allow(string fullPath) =>
        new(true, fullPath, ProjectPathAccessDenial.None, null);

    public static ProjectPathAccessResult Deny(ProjectPathAccessDenial denial, string message) =>
        new(false, null, denial, message);
}

public static class ProjectPathPolicy
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string NormalizeRelativePath(string relativePath) =>
        (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');

    public static ProjectPathAccessResult ResolveProbe(
        string? rootPath,
        string relativePath,
        bool followReparsePoints)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.InvalidRoot, "项目目录未绑定。");
        if (!Directory.Exists(rootPath))
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.NotFound, "项目目录不存在或不可访问。");

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        }
        catch (Exception exception) when (IsPathOrAccessException(exception))
        {
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.InvalidRoot, "项目目录路径无效。");
        }

        var validation = ValidateRelative(root, relativePath);
        if (!validation.Allowed) return validation;
        var target = validation.FullPath!;

        if (!followReparsePoints)
        {
            var rootLink = GetReparsePointMessage(root, Path.GetFileName(root) is { Length: > 0 } name ? name : root);
            if (rootLink is not null)
                return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.LinkOrReparsePoint, rootLink);
            var loop = FindReparsePoint(root, target);
            if (loop is not null)
                return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.LinkOrReparsePoint, loop);
        }

        return ProjectPathAccessResult.Allow(target);
    }

    public static ProjectPathAccessResult ResolveForRead(string? rootPath, string relativePath) =>
        ResolveProbe(rootPath, relativePath, followReparsePoints: false);

    public static ProjectPathAccessResult ResolveForEnumeration(string? rootPath, string relativeDirectory) =>
        ResolveProbe(rootPath, relativeDirectory, followReparsePoints: false);

    private static ProjectPathAccessResult ValidateRelative(string root, string relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.InvalidRelativePath, "只允许使用项目内相对路径。");

        var combined = normalized.Length == 0 ? root : Path.Combine(root, normalized);
        string target;
        try
        {
            target = Path.GetFullPath(combined);
        }
        catch (Exception exception) when (IsPathOrAccessException(exception))
        {
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.InvalidRelativePath, "路径无效。");
        }

        if (!IsWithinRoot(root, target))
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.OutsideRoot, "路径超出项目目录。");
        return ProjectPathAccessResult.Allow(target);
    }

    public static bool IsWithinRoot(string root, string target)
    {
        if (string.Equals(root, target, PathComparison)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return target.StartsWith(prefix, PathComparison);
    }

    public static string? FindReparsePoint(string root, string target)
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

    private static string? GetReparsePointMessage(string path, string displayName)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return $"链接或重解析点已跳过（{displayName}）。";
            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(path)
                : new FileInfo(path);
            if (!string.IsNullOrEmpty(info.LinkTarget))
                return $"符号链接已跳过（{displayName}）。";
            return null;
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
            return $"无法确认目录是否为链接（{displayName}）。";
        }
    }

    public static bool IsPathOrAccessException(Exception exception) =>
        exception is ArgumentException or NotSupportedException or PathTooLongException or
        UnauthorizedAccessException or IOException or System.Security.SecurityException;
}
