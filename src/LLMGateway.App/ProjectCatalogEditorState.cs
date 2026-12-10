using LLMGateway.Core.Inspirations;
using LLMGateway.Infrastructure.ProjectContext;

namespace LLMGateway.App;

public sealed record ProjectFolderDraft(string? Id, string FolderPath);

public sealed class ProjectCatalogEditorState
{
    public const int MaxNameLength = 120;
    public const int MaxFolders = 64;

    private readonly List<ProjectFolderDraft> _folders;

    private ProjectCatalogEditorState(
        string? projectId,
        long expectedRevision,
        string name,
        List<ProjectFolderDraft> folders)
    {
        ProjectId = projectId;
        ExpectedRevision = expectedRevision;
        Name = name;
        _folders = folders;
    }

    public string? ProjectId { get; }
    public long ExpectedRevision { get; }
    public bool IsCreateMode => ProjectId is null;
    public string Name { get; private set; }
    public IReadOnlyList<ProjectFolderDraft> Folders => _folders;

    public static ProjectCatalogEditorState FromNew(string? initialName = null, string? initialFolderPath = null)
    {
        var folders = new List<ProjectFolderDraft>();
        var state = new ProjectCatalogEditorState(
            projectId: null,
            expectedRevision: 0,
            name: initialName?.Trim() ?? string.Empty,
            folders: folders);
        if (!string.IsNullOrWhiteSpace(initialFolderPath) && !IsUnboundPath(initialFolderPath))
            state.TryAddFolder(initialFolderPath, out _);
        return state;
    }

    public static ProjectCatalogEditorState FromExisting(InspirationProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var folders = GetBoundFolders(project)
            .Select(folder => new ProjectFolderDraft(
                string.IsNullOrWhiteSpace(folder.Id) ? null : folder.Id,
                folder.FolderPath))
            .ToList();
        return new ProjectCatalogEditorState(
            project.Id,
            Math.Max(1, project.CatalogRevision),
            project.Name,
            folders);
    }

    public void SetName(string? name) => Name = name?.Trim() ?? string.Empty;

    public bool TryAddFolder(string? folderPath, out string? error)
    {
        if (_folders.Count >= MaxFolders)
        {
            error = "\u6BCF\u4E2A\u9879\u76EE\u6700\u591A\u7ED1\u5B9A 64 \u4E2A\u6587\u4EF6\u5939\u3002";
            return false;
        }

        if (!TryNormalizeFolderPath(folderPath, out var fullPath, out var pathKey, out error))
            return false;

        if (_folders.Any(item => string.Equals(NormalizeFolderKey(item.FolderPath), pathKey, StringComparison.Ordinal)))
        {
            error = "\u8BE5\u6587\u4EF6\u5939\u5DF2\u5728\u5F53\u524D\u9879\u76EE\u7ED1\u5B9A\u5217\u8868\u4E2D\u3002";
            return false;
        }

        _folders.Add(new ProjectFolderDraft(null, fullPath));
        error = null;
        return true;
    }

    public bool TryReplaceFolder(int index, string? newFolderPath, out string? error)
    {
        if (index < 0 || index >= _folders.Count)
        {
            error = "\u627E\u4E0D\u5230\u8981\u66F4\u6362\u7684\u6587\u4EF6\u5939\u6761\u76EE\u3002";
            return false;
        }

        if (!TryNormalizeFolderPath(newFolderPath, out var fullPath, out var pathKey, out error))
            return false;

        for (var i = 0; i < _folders.Count; i++)
        {
            if (i == index) continue;
            if (string.Equals(NormalizeFolderKey(_folders[i].FolderPath), pathKey, StringComparison.Ordinal))
            {
                error = "\u8BE5\u6587\u4EF6\u5939\u5DF2\u5728\u5F53\u524D\u9879\u76EE\u7ED1\u5B9A\u5217\u8868\u4E2D\u3002";
                return false;
            }
        }

        var existing = _folders[index];
        _folders[index] = new ProjectFolderDraft(existing.Id, fullPath);
        error = null;
        return true;
    }

    public bool TryUnbindFolder(int index)
    {
        if (index < 0 || index >= _folders.Count)
            return false;
        _folders.RemoveAt(index);
        return true;
    }

    public bool TryMoveUp(int index)
    {
        if (index <= 0 || index >= _folders.Count)
            return false;
        (_folders[index - 1], _folders[index]) = (_folders[index], _folders[index - 1]);
        return true;
    }

    public bool TryMoveDown(int index)
    {
        if (index < 0 || index >= _folders.Count - 1)
            return false;
        (_folders[index], _folders[index + 1]) = (_folders[index + 1], _folders[index]);
        return true;
    }

    public bool TrySetPrimary(int index)
    {
        if (index <= 0 || index >= _folders.Count)
            return false;
        var item = _folders[index];
        _folders.RemoveAt(index);
        _folders.Insert(0, item);
        return true;
    }

    public bool Validate(out string? error)
    {
        var trimmedName = Name?.Trim() ?? string.Empty;
        if (trimmedName.Length == 0)
        {
            error = "\u9879\u76EE\u540D\u79F0\u4E0D\u80FD\u4E3A\u7A7A\u3002";
            return false;
        }

        if (trimmedName.Length > MaxNameLength)
        {
            error = $"\u9879\u76EE\u540D\u79F0\u4E0D\u80FD\u8D85\u8FC7 {MaxNameLength} \u4E2A\u5B57\u7B26\u3002";
            return false;
        }

        if (IsCreateMode && _folders.Count == 0)
        {
            error = "\u521B\u5EFA\u9879\u76EE\u81F3\u5C11\u9700\u8981\u7ED1\u5B9A\u4E00\u4E2A\u6587\u4EF6\u5939\u3002";
            return false;
        }

        if (_folders.Count > MaxFolders)
        {
            error = "\u6BCF\u4E2A\u9879\u76EE\u6700\u591A\u7ED1\u5B9A 64 \u4E2A\u6587\u4EF6\u5939\u3002";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in _folders)
        {
            if (!TryNormalizeFolderPath(folder.FolderPath, out _, out var key, out error))
                return false;
            if (!seen.Add(key))
            {
                error = "\u540C\u4E00\u9879\u76EE\u4E0D\u80FD\u91CD\u590D\u7ED1\u5B9A\u76F8\u540C\u6587\u4EF6\u5939\u3002";
                return false;
            }
        }

        error = null;
        return true;
    }

    public IReadOnlyList<string> BuildCreatePaths()
        => _folders.Select(folder => folder.FolderPath).ToArray();

    public IReadOnlyList<ProjectFolderEdit> BuildUpdateEdits()
        => _folders.Select(folder => new ProjectFolderEdit(folder.Id, folder.FolderPath)).ToArray();

    public static bool IsUnboundPath(string? path)
        => string.IsNullOrWhiteSpace(path) ||
           path.StartsWith("unbound://", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<InspirationProjectFolder> GetBoundFolders(InspirationProject? project)
    {
        if (project is null)
            return [];

        if (project.Folders.Count > 0)
        {
            return project.Folders
                .Where(folder => !IsUnboundPath(folder.FolderPath))
                .ToArray();
        }

        if (!IsUnboundPath(project.FolderPath))
            return [new InspirationProjectFolder(string.Empty, project.FolderPath)];

        return [];
    }

    public static string? GetPrimaryFolderPath(InspirationProject? project)
        => GetBoundFolders(project).FirstOrDefault()?.FolderPath;

    public static string FormatProjectFolderSummary(
        InspirationProject project,
        Func<string, bool>? directoryExists = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var folders = GetBoundFolders(project);
        if (folders.Count == 0)
            return "\u672A\u7ED1\u5B9A\u6587\u4EF6\u5939 \u00B7 \u4EC5\u7075\u611F";

        var existsCheck = directoryExists ?? Directory.Exists;
        var primary = folders[0].FolderPath;
        var primaryExists = existsCheck(primary);
        if (folders.Count == 1)
            return primaryExists ? primary : "\u627E\u4E0D\u5230\u6587\u4EF6\u5939 \u00B7 " + primary;

        return primaryExists
            ? $"{primary}\uFF08\u5171 {folders.Count} \u4E2A\u6587\u4EF6\u5939\uFF09"
            : $"\u627E\u4E0D\u5230\u4E3B\u6587\u4EF6\u5939 \u00B7 {primary}\uFF08\u5171 {folders.Count} \u4E2A\u6587\u4EF6\u5939\uFF09";
    }

    public static string NormalizeFolderKey(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        var trimmed = string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
            ? full
            : Path.TrimEndingDirectorySeparator(full);
        return trimmed.ToUpperInvariant();
    }

    private static bool TryNormalizeFolderPath(
        string? rawPath,
        out string fullPath,
        out string pathKey,
        out string? error)
    {
        fullPath = string.Empty;
        pathKey = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || IsUnboundPath(rawPath))
        {
            error = "\u8BF7\u9009\u62E9\u6709\u6548\u7684\u672C\u5730\u6587\u4EF6\u5939\u8DEF\u5F84\u3002";
            return false;
        }

        var trimmed = rawPath.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = "\u6587\u4EF6\u5939\u8DEF\u5F84\u5FC5\u987B\u662F\u5B8C\u6574\u7684\u7EDD\u5BF9\u8DEF\u5F84\u3002";
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(fullPath);
            if (!string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
                fullPath = Path.TrimEndingDirectorySeparator(fullPath);
            pathKey = NormalizeFolderKey(fullPath);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "\u6587\u4EF6\u5939\u8DEF\u5F84\u683C\u5F0F\u65E0\u6548\u3002";
            return false;
        }
    }
}
