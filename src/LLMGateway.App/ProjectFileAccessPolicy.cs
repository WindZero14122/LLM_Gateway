using LLMGateway.Core.ProjectContext;

namespace LLMGateway.App;

public enum ProjectFileAccessDenial
{
    None = 0,
    InvalidRoot = 1,
    InvalidRelativePath = 2,
    OutsideRoot = 3,
    LinkOrReparsePoint = 4,
    NotFound = 5,
    AccessDenied = 6,
    Unsupported = 7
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
        var result = ProjectPathPolicy.ResolveProbe(rootPath, relativePath, followReparsePoints);
        return MapResult(result);
    }

    public static ProjectFileAccessResult ResolveForRead(string? rootPath, string relativePath) =>
        MapResult(ProjectPathPolicy.ResolveForRead(rootPath, relativePath));

    public static ProjectFileAccessResult ResolveForEnumeration(string? rootPath, string relativeDirectory) =>
        MapResult(ProjectPathPolicy.ResolveForEnumeration(rootPath, relativeDirectory));

    public static bool IsTextFile(string name) => TextExtensions.Contains(Path.GetExtension(name));

    public static bool IsMarkdownFile(string name)
    {
        var extension = Path.GetExtension(name);
        return extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsImageFile(string name) => ImageExtensions.Contains(Path.GetExtension(name));

    public static bool IsOpenableFile(string name) =>
        OpenableExtensions.Contains(Path.GetExtension(name));

    public static bool IsExecutableFile(string name) =>
        string.Equals(Path.GetExtension(name), ".exe", StringComparison.OrdinalIgnoreCase);

    public static bool IsBlockedFile(string name) =>
        BlockedExtensions.Contains(Path.GetExtension(name));

    public static bool CanOpenExternally(string name)
    {
        var extension = Path.GetExtension(name);
        if (string.IsNullOrEmpty(extension)) return false;
        return OpenableExtensions.Contains(extension) && !BlockedExtensions.Contains(extension);
    }

    public static string NormalizeRelativePath(string relativePath) =>
        ProjectPathPolicy.NormalizeRelativePath(relativePath);

    private static HashSet<string> BuildExtensions(params string[] extensions) =>
        new(extensions, StringComparer.OrdinalIgnoreCase);

    private static ProjectFileAccessResult MapResult(ProjectPathAccessResult r) =>
        new(r.Allowed, r.FullPath, (ProjectFileAccessDenial)r.Denial, r.Message);
}
