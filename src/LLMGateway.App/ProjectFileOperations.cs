using LLMGateway.Core.ProjectContext;

namespace LLMGateway.App;

public enum ProjectFileOperationError
{
    None = 0,
    InvalidName = 1,
    OutsideRoot = 2,
    LinkOrReparsePoint = 3,
    NotFound = 4,
    AlreadyExists = 5,
    InvalidMoveTarget = 6,
    AccessDenied = 7,
    IoError = 8,
    Cancelled = 9
}

public enum ProjectFileConflictPolicy
{
    Skip = 0,
    KeepBoth = 1
}

public sealed record ProjectFileNameValidation(
    bool IsValid,
    string? ErrorMessage)
{
    public static ProjectFileNameValidation Ok { get; } = new(true, null);

    public static ProjectFileNameValidation Fail(string message) => new(false, message);
}

public sealed record ProjectFileOperationResult(
    bool Succeeded,
    string? TargetRelativePath,
    string? Message,
    ProjectFileOperationError Error = ProjectFileOperationError.None)
{
    public static ProjectFileOperationResult Ok(string? targetRelativePath, string? message = null) =>
        new(true, targetRelativePath, message, ProjectFileOperationError.None);

    public static ProjectFileOperationResult Fail(ProjectFileOperationError error, string message) =>
        new(false, null, message, error);
}

public sealed record ProjectFileBatchResult(
    int SucceededCount,
    int SkippedCount,
    IReadOnlyList<string> CreatedRelativePaths,
    IReadOnlyList<string> Errors,
    int SkippedLinksCount = 0);

public interface IProjectFileTrashService
{
    void MoveFileToTrash(string fullPath);
    void MoveDirectoryToTrash(string fullPath);
}

/// <summary>
/// Platform-neutral, root-confined filesystem operations for the sidebar file
/// browser. Every operation re-validates paths through ProjectPathPolicy without
/// following reparse points or links, never silently overwrites existing items,
/// and returns structured results instead of throwing recoverable IO errors.
/// </summary>
public static class ProjectFileOperations
{
    private const int MaxNameLength = 255;
    private const int MaxDuplicateAttempts = 9999;

    private static readonly char[] InvalidFileNameChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static ProjectFileNameValidation ValidateEntryName(string? name)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrWhiteSpace(name))
            return ProjectFileNameValidation.Fail("名称不能为空。");

        if (name.Length > MaxNameLength)
            return ProjectFileNameValidation.Fail($"名称过长（最多 {MaxNameLength} 个字符）。");

        if (name is "." or "..")
            return ProjectFileNameValidation.Fail("名称不能为 “.” 或 “..”。");

        if (name.EndsWith('.') || name.EndsWith(' '))
            return ProjectFileNameValidation.Fail("名称不能以空格或句点结尾。");

        foreach (var ch in name)
        {
            if (char.IsControl(ch) || Array.IndexOf(InvalidFileNameChars, ch) >= 0)
                return ProjectFileNameValidation.Fail("名称不能包含 / \\ : * ? \" < > | 或控制字符。");
        }

        var dotIndex = name.IndexOf('.');
        var baseName = (dotIndex >= 0 ? name[..dotIndex] : name).TrimEnd(' ');
        if (ReservedWindowsNames.Contains(baseName))
            return ProjectFileNameValidation.Fail($"“{baseName}” 是系统保留名称，无法使用。");

        return ProjectFileNameValidation.Ok;
    }

    public static (int Start, int Length) GetRenameSelectionRange(string name, bool isDirectory)
    {
        if (string.IsNullOrEmpty(name)) return (0, 0);
        if (isDirectory) return (0, name.Length);

        var lastDot = name.LastIndexOf('.');
        return lastDot > 0 ? (0, lastDot) : (0, name.Length);
    }

    public static string GetParentRelativePath(string? relativePath)
    {
        var normalized = ProjectPathPolicy.NormalizeRelativePath(relativePath ?? string.Empty);
        if (normalized.Length == 0) return string.Empty;
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash <= 0 ? string.Empty : normalized[..lastSlash];
    }

    public static string CombineRelativePath(string? parentRelativeDirectory, string name)
    {
        var parent = ProjectPathPolicy.NormalizeRelativePath(parentRelativeDirectory ?? string.Empty);
        return parent.Length == 0 ? name : parent + "/" + name;
    }

    public static bool IsSameOrDescendant(string ancestorRelativePath, string candidateRelativePath)
    {
        var ancestor = ProjectPathPolicy.NormalizeRelativePath(ancestorRelativePath);
        var candidate = ProjectPathPolicy.NormalizeRelativePath(candidateRelativePath);
        if (ancestor.Length == 0) return true;
        if (string.Equals(ancestor, candidate, PathComparison)) return true;
        return candidate.StartsWith(ancestor + "/", PathComparison);
    }

    public static string ResolveDropTargetDirectory(string? hoveredRelativePath, ProjectFileEntryKind? hoveredKind)
    {
        if (string.IsNullOrWhiteSpace(hoveredRelativePath) || hoveredKind is null or ProjectFileEntryKind.LoadMore)
            return string.Empty;

        var normalized = ProjectPathPolicy.NormalizeRelativePath(hoveredRelativePath);
        return hoveredKind == ProjectFileEntryKind.Directory
            ? normalized
            : GetParentRelativePath(normalized);
    }

    public static bool CanMove(string? sourceRelativePath, string? targetDirectoryRelativePath)
    {
        var source = ProjectPathPolicy.NormalizeRelativePath(sourceRelativePath ?? string.Empty);
        if (source.Length == 0) return false;
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);
        if (IsSameOrDescendant(source, targetDir)) return false;
        var sourceParent = GetParentRelativePath(source);
        return !string.Equals(sourceParent, targetDir, PathComparison);
    }

    public static bool CanCopy(string? sourceRelativePath, string? targetDirectoryRelativePath)
    {
        var source = ProjectPathPolicy.NormalizeRelativePath(sourceRelativePath ?? string.Empty);
        if (source.Length == 0) return false;
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);
        return !IsSameOrDescendant(source, targetDir);
    }

    public static IReadOnlyList<string> NormalizeBatchSelectionPaths(IEnumerable<string?> relativePaths)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);
        var ordered = new List<string>();
        var set = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var raw in relativePaths)
        {
            var normalized = ProjectPathPolicy.NormalizeRelativePath(raw ?? string.Empty);
            if (normalized.Length == 0) continue;
            if (set.Add(normalized))
                ordered.Add(normalized);
        }

        if (ordered.Count <= 1)
            return ordered;

        var result = new List<string>(ordered.Count);
        foreach (var path in ordered)
        {
            var hasSelectedAncestor = false;
            var parent = GetParentRelativePath(path);
            while (parent.Length > 0)
            {
                if (set.Contains(parent))
                {
                    hasSelectedAncestor = true;
                    break;
                }
                parent = GetParentRelativePath(parent);
            }

            if (!hasSelectedAncestor)
                result.Add(path);
        }

        return result;
    }

    public static string ResolveTargetDirectoryForSelection(
        IReadOnlyList<(string RelativePath, ProjectFileEntryKind Kind)> selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.Count == 0)
            return string.Empty;

        if (selection.Count == 1)
        {
            var (relativePath, kind) = selection[0];
            var normalized = ProjectPathPolicy.NormalizeRelativePath(relativePath);
            if (normalized.Length == 0) return string.Empty;
            return kind == ProjectFileEntryKind.Directory
                ? normalized
                : GetParentRelativePath(normalized);
        }

        var normalizedPaths = NormalizeBatchSelectionPaths(selection.Select(item => item.RelativePath));
        if (normalizedPaths.Count == 0)
            return string.Empty;

        var commonParent = GetParentRelativePath(normalizedPaths[0]);
        for (var i = 1; i < normalizedPaths.Count; i++)
        {
            if (!string.Equals(commonParent, GetParentRelativePath(normalizedPaths[i]), PathComparison))
                return string.Empty;
        }

        return commonParent;
    }

    public static bool CanMoveBatch(IEnumerable<string?> sourceRelativePaths, string? targetDirectoryRelativePath)
    {
        var sources = NormalizeBatchSelectionPaths(sourceRelativePaths);
        if (sources.Count == 0) return false;
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);

        var anyMovable = false;
        foreach (var source in sources)
        {
            if (IsSameOrDescendant(source, targetDir))
                return false;
            if (CanMove(source, targetDir))
                anyMovable = true;
        }

        return anyMovable;
    }

    public static bool CanCopyBatch(IEnumerable<string?> sourceRelativePaths, string? targetDirectoryRelativePath)
    {
        var sources = NormalizeBatchSelectionPaths(sourceRelativePaths);
        if (sources.Count == 0) return false;
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);

        var anyCopyable = false;
        foreach (var source in sources)
        {
            if (IsSameOrDescendant(source, targetDir))
                return false;
            if (CanCopy(source, targetDir))
                anyCopyable = true;
        }

        return anyCopyable;
    }

    public static ProjectFileBatchResult MoveBatch(
        string? rootPath,
        IEnumerable<string?> sourceRelativePaths,
        string? targetDirectoryRelativePath,
        CancellationToken cancellationToken = default)
    {
        var sources = NormalizeBatchSelectionPaths(sourceRelativePaths);
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);
        var moved = new List<string>();
        var errors = new List<string>();
        var skipped = 0;

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(GetParentRelativePath(source), targetDir, PathComparison))
            {
                skipped++;
                continue;
            }

            var result = Move(rootPath, source, targetDir);
            if (result.Succeeded && result.TargetRelativePath is not null)
                moved.Add(result.TargetRelativePath);
            else if (!result.Succeeded)
                errors.Add(result.Message ?? $"移动 “{source}” 失败。");
        }

        return new ProjectFileBatchResult(moved.Count, skipped, moved, errors);
    }

    public static ProjectFileBatchResult CopyBatch(
        string? rootPath,
        IEnumerable<string?> sourceRelativePaths,
        string? targetDirectoryRelativePath,
        bool allowAutoRename = true,
        bool forceDuplicateSuffix = false,
        CancellationToken cancellationToken = default)
    {
        var sources = NormalizeBatchSelectionPaths(sourceRelativePaths);
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);
        var copied = new List<string>();
        var errors = new List<string>();

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = Copy(rootPath, source, targetDir, allowAutoRename, forceDuplicateSuffix, cancellationToken);
            if (result.Succeeded && result.TargetRelativePath is not null)
                copied.Add(result.TargetRelativePath);
            else if (!result.Succeeded)
                errors.Add(result.Message ?? $"复制 “{source}” 失败。");
        }

        return new ProjectFileBatchResult(copied.Count, 0, copied, errors);
    }

    public static ProjectFileBatchResult DuplicateBatch(
        string? rootPath,
        IEnumerable<string?> sourceRelativePaths,
        CancellationToken cancellationToken = default)
    {
        var sources = NormalizeBatchSelectionPaths(sourceRelativePaths);
        var duplicated = new List<string>();
        var errors = new List<string>();

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parentDir = GetParentRelativePath(source);
            var result = Copy(rootPath, source, parentDir, allowAutoRename: true, forceDuplicateSuffix: true, cancellationToken);
            if (result.Succeeded && result.TargetRelativePath is not null)
                duplicated.Add(result.TargetRelativePath);
            else if (!result.Succeeded)
                errors.Add(result.Message ?? $"创建 “{source}” 的副本失败。");
        }

        return new ProjectFileBatchResult(duplicated.Count, 0, duplicated, errors);
    }

    public static ProjectFileBatchResult DeleteBatch(
        string? rootPath,
        IEnumerable<string?> relativePaths,
        bool permanent,
        IProjectFileTrashService? trashService,
        CancellationToken cancellationToken = default)
    {
        var sources = NormalizeBatchSelectionPaths(relativePaths);
        var deleted = new List<string>();
        var errors = new List<string>();

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = Delete(rootPath, source, permanent, trashService);
            if (result.Succeeded)
                deleted.Add(result.TargetRelativePath ?? source);
            else
                errors.Add(result.Message ?? $"删除 “{source}” 失败。");
        }

        return new ProjectFileBatchResult(deleted.Count, 0, deleted, errors);
    }

    public static string? ResolvePostDeleteFocusPath(
        IReadOnlyList<string> orderedRowPaths,
        IEnumerable<string> deletedRelativePaths)
    {
        ArgumentNullException.ThrowIfNull(orderedRowPaths);
        var deleted = NormalizeBatchSelectionPaths(deletedRelativePaths);
        if (orderedRowPaths.Count == 0 || deleted.Count == 0)
            return null;

        var isDeleted = new bool[orderedRowPaths.Count];
        var firstDeletedIndex = -1;
        for (var i = 0; i < orderedRowPaths.Count; i++)
        {
            var rowPath = orderedRowPaths[i];
            if (deleted.Any(d => IsSameOrDescendant(d, rowPath)))
            {
                isDeleted[i] = true;
                if (firstDeletedIndex < 0) firstDeletedIndex = i;
            }
        }

        if (firstDeletedIndex < 0)
            return null;

        for (var i = firstDeletedIndex + 1; i < orderedRowPaths.Count; i++)
        {
            if (!isDeleted[i])
                return orderedRowPaths[i];
        }

        for (var i = firstDeletedIndex - 1; i >= 0; i--)
        {
            if (!isDeleted[i])
                return orderedRowPaths[i];
        }

        return null;
    }

    public static (string Stem, string Extension) SplitName(string name, bool isDirectory)
    {
        if (isDirectory || string.IsNullOrEmpty(name)) return (name, string.Empty);
        var lastDot = name.LastIndexOf('.');
        return lastDot > 0 ? (name[..lastDot], name[lastDot..]) : (name, string.Empty);
    }

    public static string SuggestCopyName(string targetDirectoryFullPath, string name, bool isDirectory, bool forceSuffix)
    {
        if (!forceSuffix && !AnyEntryExists(Path.Combine(targetDirectoryFullPath, name)))
            return name;

        var (stem, extension) = SplitName(name, isDirectory);
        if (forceSuffix)
        {
            var first = $"{stem} - 副本{extension}";
            if (!AnyEntryExists(Path.Combine(targetDirectoryFullPath, first)))
                return first;

            for (var index = 2; index <= MaxDuplicateAttempts; index++)
            {
                var candidate = $"{stem} - 副本 ({index}){extension}";
                if (!AnyEntryExists(Path.Combine(targetDirectoryFullPath, candidate)))
                    return candidate;
            }
        }
        else
        {
            for (var index = 2; index <= MaxDuplicateAttempts; index++)
            {
                var candidate = $"{stem} ({index}){extension}";
                if (!AnyEntryExists(Path.Combine(targetDirectoryFullPath, candidate)))
                    return candidate;
            }
        }

        throw new IOException("无法为副本生成不冲突的名称。");
    }

    public static ProjectFileOperationResult CreateFile(string? rootPath, string? parentRelativeDirectory, string? name)
    {
        var nameValidation = ValidateEntryName(name);
        if (!nameValidation.IsValid)
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidName, nameValidation.ErrorMessage!);

        var parentDir = ProjectPathPolicy.NormalizeRelativePath(parentRelativeDirectory ?? string.Empty);
        var parentResolution = ResolveExistingDirectory(rootPath, parentDir);
        if (!parentResolution.Allowed)
            return MapDenial(parentResolution);

        var targetRelative = CombineRelativePath(parentDir, name!);
        var targetResolution = ProjectPathPolicy.ResolveProbe(rootPath, targetRelative, followReparsePoints: false);
        if (!targetResolution.Allowed)
            return MapDenial(targetResolution);

        var targetFull = targetResolution.FullPath!;
        if (AnyEntryExists(targetFull))
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.AlreadyExists, $"已存在同名文件或文件夹：“{name}”。");

        try
        {
            using var stream = new FileStream(targetFull, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return ProjectFileOperationResult.Ok(targetRelative, $"已创建文件 “{name}”。");
        }
        catch (IOException) when (AnyEntryExists(targetFull))
        {
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.AlreadyExists, $"已存在同名文件或文件夹：“{name}”。");
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MapException(ex, "创建文件失败");
        }
    }

    public static ProjectFileOperationResult CreateDirectory(string? rootPath, string? parentRelativeDirectory, string? name)
    {
        var nameValidation = ValidateEntryName(name);
        if (!nameValidation.IsValid)
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidName, nameValidation.ErrorMessage!);

        var parentDir = ProjectPathPolicy.NormalizeRelativePath(parentRelativeDirectory ?? string.Empty);
        var parentResolution = ResolveExistingDirectory(rootPath, parentDir);
        if (!parentResolution.Allowed)
            return MapDenial(parentResolution);

        var targetRelative = CombineRelativePath(parentDir, name!);
        var targetResolution = ProjectPathPolicy.ResolveProbe(rootPath, targetRelative, followReparsePoints: false);
        if (!targetResolution.Allowed)
            return MapDenial(targetResolution);

        var targetFull = targetResolution.FullPath!;
        if (AnyEntryExists(targetFull))
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.AlreadyExists, $"已存在同名文件或文件夹：“{name}”。");

        try
        {
            Directory.CreateDirectory(targetFull);
            return ProjectFileOperationResult.Ok(targetRelative, $"已创建文件夹 “{name}”。");
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MapException(ex, "创建文件夹失败");
        }
    }

    public static ProjectFileOperationResult Rename(string? rootPath, string? relativePath, string? newName)
    {
        var nameValidation = ValidateEntryName(newName);
        if (!nameValidation.IsValid)
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidName, nameValidation.ErrorMessage!);

        var sourceRelative = ProjectPathPolicy.NormalizeRelativePath(relativePath ?? string.Empty);
        if (sourceRelative.Length == 0)
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidMoveTarget, "不能重命名项目根目录。");

        var sourceResolution = ResolveExistingEntry(rootPath, sourceRelative);
        if (!sourceResolution.Allowed)
            return MapDenial(sourceResolution);

        var sourceFull = sourceResolution.FullPath!;
        var oldName = Path.GetFileName(sourceFull);
        if (string.Equals(oldName, newName, StringComparison.Ordinal))
            return ProjectFileOperationResult.Ok(sourceRelative);

        var parentRelative = GetParentRelativePath(sourceRelative);
        var targetRelative = CombineRelativePath(parentRelative, newName!);
        var targetResolution = ProjectPathPolicy.ResolveProbe(rootPath, targetRelative, followReparsePoints: false);
        if (!targetResolution.Allowed)
            return MapDenial(targetResolution);

        var targetFull = targetResolution.FullPath!;
        var isDirectory = Directory.Exists(sourceFull);
        var isCaseOnlyRename = OperatingSystem.IsWindows() &&
            string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase);

        if (!isCaseOnlyRename && AnyEntryExists(targetFull))
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.AlreadyExists, $"已存在同名文件或文件夹：“{newName}”。");

        try
        {
            if (isCaseOnlyRename)
            {
                var parentFull = Path.GetDirectoryName(sourceFull)!;
                var tempFull = Path.Combine(parentFull, ".llmgw-rename-" + Guid.NewGuid().ToString("N"));
                MoveEntry(sourceFull, tempFull, isDirectory);
                try
                {
                    MoveEntry(tempFull, targetFull, isDirectory);
                }
                catch
                {
                    try { MoveEntry(tempFull, sourceFull, isDirectory); } catch { }
                    throw;
                }
            }
            else
            {
                MoveEntry(sourceFull, targetFull, isDirectory);
            }

            return ProjectFileOperationResult.Ok(targetRelative, $"已重命名为 “{newName}”。");
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MapException(ex, "重命名失败");
        }
    }

    public static ProjectFileOperationResult Move(string? rootPath, string? sourceRelativePath, string? targetDirectoryRelativePath)
    {
        var sourceRelative = ProjectPathPolicy.NormalizeRelativePath(sourceRelativePath ?? string.Empty);
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);

        if (sourceRelative.Length == 0)
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidMoveTarget, "不能移动项目根目录。");

        if (IsSameOrDescendant(sourceRelative, targetDir))
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidMoveTarget, "不能将文件夹移动到自身或其子文件夹内。");

        if (string.Equals(GetParentRelativePath(sourceRelative), targetDir, PathComparison))
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidMoveTarget, "目标位置与当前所在文件夹相同。");

        var sourceResolution = ResolveExistingEntry(rootPath, sourceRelative);
        if (!sourceResolution.Allowed)
            return MapDenial(sourceResolution);

        var targetDirResolution = ResolveExistingDirectory(rootPath, targetDir);
        if (!targetDirResolution.Allowed)
            return MapDenial(targetDirResolution);

        var sourceFull = sourceResolution.FullPath!;
        var entryName = Path.GetFileName(sourceFull);
        var targetRelative = CombineRelativePath(targetDir, entryName);
        var targetResolution = ProjectPathPolicy.ResolveProbe(rootPath, targetRelative, followReparsePoints: false);
        if (!targetResolution.Allowed)
            return MapDenial(targetResolution);

        var targetFull = targetResolution.FullPath!;
        if (AnyEntryExists(targetFull))
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.AlreadyExists, $"目标文件夹中已存在 “{entryName}”。");

        try
        {
            MoveEntry(sourceFull, targetFull, Directory.Exists(sourceFull));
            var targetLabel = targetDir.Length == 0 ? "项目根目录" : targetDir;
            return ProjectFileOperationResult.Ok(targetRelative, $"已将 “{entryName}” 移动到 {targetLabel}。");
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MapException(ex, "移动失败");
        }
    }

    public static ProjectFileOperationResult Copy(
        string? rootPath,
        string? sourceRelativePath,
        string? targetDirectoryRelativePath,
        bool allowAutoRename = false,
        bool forceDuplicateSuffix = false,
        CancellationToken cancellationToken = default)
    {
        var sourceRelative = ProjectPathPolicy.NormalizeRelativePath(sourceRelativePath ?? string.Empty);
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);

        if (sourceRelative.Length == 0)
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidMoveTarget, "不能复制项目根目录。");

        if (IsSameOrDescendant(sourceRelative, targetDir))
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidMoveTarget, "不能将文件夹复制到自身或其子文件夹内。");

        var sourceResolution = ResolveExistingEntry(rootPath, sourceRelative);
        if (!sourceResolution.Allowed)
            return MapDenial(sourceResolution);

        var targetDirResolution = ResolveExistingDirectory(rootPath, targetDir);
        if (!targetDirResolution.Allowed)
            return MapDenial(targetDirResolution);

        var sourceFull = sourceResolution.FullPath!;
        var targetDirFull = targetDirResolution.FullPath!;
        var isDirectory = Directory.Exists(sourceFull);
        var entryName = Path.GetFileName(sourceFull);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string targetName;
            if (allowAutoRename || forceDuplicateSuffix)
            {
                targetName = SuggestCopyName(targetDirFull, entryName, isDirectory, forceDuplicateSuffix);
            }
            else
            {
                targetName = entryName;
                if (AnyEntryExists(Path.Combine(targetDirFull, targetName)))
                    return ProjectFileOperationResult.Fail(ProjectFileOperationError.AlreadyExists, $"目标文件夹中已存在 “{targetName}”。");
            }

            var targetRelative = CombineRelativePath(targetDir, targetName);
            var targetResolution = ProjectPathPolicy.ResolveProbe(rootPath, targetRelative, followReparsePoints: false);
            if (!targetResolution.Allowed)
                return MapDenial(targetResolution);

            var skippedLinks = 0;
            if (isDirectory)
                CopyDirectorySafely(sourceFull, targetResolution.FullPath!, ref skippedLinks, cancellationToken);
            else
                CopyFileSafely(sourceFull, targetResolution.FullPath!);

            var message = skippedLinks > 0
                ? $"已复制为 “{targetName}”（已跳过 {skippedLinks} 个链接或重解析点）。"
                : forceDuplicateSuffix
                    ? $"已创建副本 “{targetName}”。"
                    : $"已复制为 “{targetName}”。";
            return ProjectFileOperationResult.Ok(targetRelative, message);
        }
        catch (OperationCanceledException)
        {
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.Cancelled, "操作已取消。");
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MapException(ex, "复制失败");
        }
    }

    public static ProjectFileBatchResult ImportExternalItems(
        string? rootPath,
        IReadOnlyList<string> externalPaths,
        string? targetDirectoryRelativePath,
        ProjectFileConflictPolicy conflictPolicy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(externalPaths);
        var targetDir = ProjectPathPolicy.NormalizeRelativePath(targetDirectoryRelativePath ?? string.Empty);
        var targetDirResolution = ResolveExistingDirectory(rootPath, targetDir);
        if (!targetDirResolution.Allowed)
            return new ProjectFileBatchResult(0, 0, [], [targetDirResolution.Message ?? "无法访问目标目录。"]);

        var targetDirFull = targetDirResolution.FullPath!;
        var created = new List<string>();
        var errors = new List<string>();
        var skipped = 0;
        var skippedLinks = 0;

        foreach (var rawPath in externalPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                skipped++;
                continue;
            }

            string sourceFull;
            try
            {
                sourceFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                errors.Add($"无法解析路径 “{rawPath}”：{ex.Message}");
                continue;
            }

            if (!AnyEntryExists(sourceFull))
            {
                errors.Add($"找不到要导入的项：“{Path.GetFileName(sourceFull)}”。");
                continue;
            }

            if (IsReparsePointOrLink(sourceFull))
            {
                skippedLinks++;
                skipped++;
                continue;
            }

            var isDirectory = Directory.Exists(sourceFull);
            if (isDirectory && ProjectPathPolicy.IsWithinRoot(sourceFull, targetDirFull))
            {
                errors.Add($"不能将文件夹 “{Path.GetFileName(sourceFull)}” 导入到自身或其子文件夹内。");
                continue;
            }

            var sourceName = Path.GetFileName(sourceFull);
            var validation = ValidateEntryName(sourceName);
            if (!validation.IsValid)
            {
                errors.Add($"无法导入 “{sourceName}”：{validation.ErrorMessage}");
                continue;
            }

            try
            {
                var candidateFull = Path.Combine(targetDirFull, sourceName);
                string targetName;
                if (AnyEntryExists(candidateFull))
                {
                    if (conflictPolicy == ProjectFileConflictPolicy.Skip)
                    {
                        skipped++;
                        continue;
                    }

                    targetName = SuggestCopyName(targetDirFull, sourceName, isDirectory, forceSuffix: false);
                }
                else
                {
                    targetName = sourceName;
                }

                var targetRelative = CombineRelativePath(targetDir, targetName);
                var targetResolution = ProjectPathPolicy.ResolveProbe(rootPath, targetRelative, followReparsePoints: false);
                if (!targetResolution.Allowed)
                {
                    errors.Add(targetResolution.Message ?? $"无法导入 “{sourceName}”。");
                    continue;
                }

                if (isDirectory)
                    CopyDirectorySafely(sourceFull, targetResolution.FullPath!, ref skippedLinks, cancellationToken);
                else
                    CopyFileSafely(sourceFull, targetResolution.FullPath!);

                created.Add(targetRelative);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                errors.Add($"导入 “{sourceName}” 失败：{ex.Message}");
            }
        }

        return new ProjectFileBatchResult(created.Count, skipped, created, errors, skippedLinks);
    }

    public static ProjectFileOperationResult Delete(
        string? rootPath,
        string? relativePath,
        bool permanent,
        IProjectFileTrashService? trashService)
    {
        var sourceRelative = ProjectPathPolicy.NormalizeRelativePath(relativePath ?? string.Empty);
        if (sourceRelative.Length == 0)
            return ProjectFileOperationResult.Fail(ProjectFileOperationError.InvalidMoveTarget, "不能删除项目根目录。");

        var sourceResolution = ResolveExistingEntry(rootPath, sourceRelative);
        if (!sourceResolution.Allowed)
            return MapDenial(sourceResolution);

        var sourceFull = sourceResolution.FullPath!;
        var entryName = Path.GetFileName(sourceFull);
        var isDirectory = Directory.Exists(sourceFull);

        try
        {
            if (permanent)
            {
                if (isDirectory)
                    Directory.Delete(sourceFull, recursive: true);
                else
                    File.Delete(sourceFull);

                return ProjectFileOperationResult.Ok(sourceRelative, $"已彻底删除 “{entryName}”。");
            }

            if (trashService is null)
                return ProjectFileOperationResult.Fail(ProjectFileOperationError.IoError, "当前环境不支持移至回收站。");

            if (isDirectory)
                trashService.MoveDirectoryToTrash(sourceFull);
            else
                trashService.MoveFileToTrash(sourceFull);

            return ProjectFileOperationResult.Ok(sourceRelative, $"已将 “{entryName}” 移至回收站。");
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return MapException(ex, permanent ? "删除失败" : "移至回收站失败");
        }
    }

    public static bool AnyEntryExists(string fullPath)
    {
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
            return true;

        try
        {
            _ = File.GetAttributes(fullPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ProjectPathAccessResult ResolveExistingDirectory(string? rootPath, string relativeDirectory)
    {
        var resolution = ProjectPathPolicy.ResolveProbe(rootPath, relativeDirectory, followReparsePoints: false);
        if (!resolution.Allowed) return resolution;

        if (!Directory.Exists(resolution.FullPath!))
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.NotFound, "目标文件夹不存在或不可访问。");

        return resolution;
    }

    private static ProjectPathAccessResult ResolveExistingEntry(string? rootPath, string relativePath)
    {
        var resolution = ProjectPathPolicy.ResolveProbe(rootPath, relativePath, followReparsePoints: false);
        if (!resolution.Allowed) return resolution;

        var full = resolution.FullPath!;
        if (!File.Exists(full) && !Directory.Exists(full))
            return ProjectPathAccessResult.Deny(ProjectPathAccessDenial.NotFound, "文件或文件夹不存在，可能已被移动或删除。");

        return resolution;
    }

    private static bool IsReparsePointOrLink(string fullPath)
    {
        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return true;

            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(fullPath)
                : new FileInfo(fullPath);
            return !string.IsNullOrEmpty(info.LinkTarget);
        }
        catch
        {
            return true;
        }
    }

    private static void MoveEntry(string sourceFull, string targetFull, bool isDirectory)
    {
        if (isDirectory)
            Directory.Move(sourceFull, targetFull);
        else
            File.Move(sourceFull, targetFull);
    }

    private static void CopyFileSafely(string sourceFull, string targetFull)
    {
        using var input = new FileStream(sourceFull, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(targetFull, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static void CopyDirectorySafely(
        string sourceDirectory,
        string targetDirectory,
        ref int skippedLinks,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);
        foreach (var entry in new DirectoryInfo(sourceDirectory).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || !string.IsNullOrEmpty(entry.LinkTarget))
            {
                skippedLinks++;
                continue;
            }

            var destination = Path.Combine(targetDirectory, entry.Name);
            if ((entry.Attributes & FileAttributes.Directory) != 0)
                CopyDirectorySafely(entry.FullName, destination, ref skippedLinks, cancellationToken);
            else
                CopyFileSafely(entry.FullName, destination);
        }
    }

    private static ProjectFileOperationResult MapDenial(ProjectPathAccessResult result)
    {
        var error = result.Denial switch
        {
            ProjectPathAccessDenial.InvalidRelativePath => ProjectFileOperationError.InvalidName,
            ProjectPathAccessDenial.OutsideRoot => ProjectFileOperationError.OutsideRoot,
            ProjectPathAccessDenial.LinkOrReparsePoint => ProjectFileOperationError.LinkOrReparsePoint,
            ProjectPathAccessDenial.NotFound => ProjectFileOperationError.NotFound,
            ProjectPathAccessDenial.AccessDenied => ProjectFileOperationError.AccessDenied,
            _ => ProjectFileOperationError.IoError
        };
        return ProjectFileOperationResult.Fail(error, result.Message ?? "无法访问该路径。");
    }

    private static ProjectFileOperationResult MapException(Exception ex, string prefix)
    {
        var error = ex is UnauthorizedAccessException or System.Security.SecurityException
            ? ProjectFileOperationError.AccessDenied
            : ProjectFileOperationError.IoError;
        return ProjectFileOperationResult.Fail(error, $"{prefix}：{ex.Message}");
    }

    private static bool IsRecoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or
        NotSupportedException or PathTooLongException or ArgumentException;
}
