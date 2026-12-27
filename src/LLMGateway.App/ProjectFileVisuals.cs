using System.Globalization;

namespace LLMGateway.App;

/// <summary>
/// Icon/label group shown for one entry of the sidebar file tree.
/// </summary>
public enum ProjectFileCategory
{
    Unknown = 0,
    Directory,
    Markdown,
    PlainText,
    Code,
    Config,
    Script,
    Image,
    Pdf,
    Document,
    Spreadsheet,
    Presentation,
    Archive,
    Font,
    Binary,
    Link,
    Unavailable,
    LoadMore
}

/// <summary>
/// Classification, glyph and text rules for the sidebar file tree. This file
/// deliberately avoids WinUI types so the platform-neutral test project can link
/// and unit-test it (see tests/LLMGateway.Tests/LLMGateway.Tests.csproj).
/// </summary>
public static class ProjectFileVisuals
{
    // Glyphs are chosen from the two symbol fonts a theme-resolved FontIcon can
    // land on: "Segoe Fluent Icons" (Windows 11) and "Segoe MDL2 Assets"
    // (Windows 10). No FontIcon in this app sets FontFamily explicitly, so every
    // code point below must exist in both fonts. The entry glyphs are pairwise
    // distinct in both fonts; note that U+E7C3 and U+E8A5 render identically, so
    // Markdown uses U+E8A1 instead.
    public const string DirectoryGlyph = "\uE8B7";
    public const string MarkdownGlyph = "\uE8A1";
    public const string PlainTextGlyph = "\uE8A5";
    public const string CodeGlyph = "\uE943";
    public const string ConfigGlyph = "\uE713";
    public const string ScriptGlyph = "\uE756";
    public const string ImageGlyph = "\uE8B9";
    public const string PdfGlyph = "\uEA90";
    public const string DocumentGlyph = "\uE7C4";
    public const string SpreadsheetGlyph = "\uE80A";
    public const string PresentationGlyph = "\uE8B2";
    public const string ArchiveGlyph = "\uE7B8";
    public const string FontGlyph = "\uE8D2";
    public const string BinaryGlyph = "\uE950";
    public const string UnknownGlyph = "\uE8FF";
    public const string LinkGlyph = "\uE71B";
    public const string UnavailableGlyph = "\uE7BA";
    public const string LoadMoreGlyph = "\uE710";

    // Command glyphs for the file tree context menu and toolbar.
    public const string ExpandGlyph = "\uE70D";
    public const string CollapseGlyph = "\uE70E";
    public const string OpenGlyph = "\uE8E5";
    public const string ViewGlyph = "\uE890";
    public const string OpenFolderGlyph = "\uE838";
    public const string CopyGlyph = "\uE8C8";
    public const string RefreshGlyph = "\uE72C";
    public const string InfoGlyph = "\uE946";
    public const string NewFileGlyph = "\uE8A5";
    public const string NewFolderGlyph = "\uE8F4";
    public const string RenameGlyph = "\uE8AC";
    public const string CutGlyph = "\uE8C6";
    public const string DuplicateGlyph = "\uE8C8";
    public const string PasteGlyph = "\uE77F";
    public const string DeleteGlyph = "\uE74D";

    private static readonly (ProjectFileCategory Category, string Glyph, string Label)[] EntryVisuals =
    {
        (ProjectFileCategory.Directory, DirectoryGlyph, "目录"),
        (ProjectFileCategory.Markdown, MarkdownGlyph, "Markdown 文档"),
        (ProjectFileCategory.PlainText, PlainTextGlyph, "纯文本"),
        (ProjectFileCategory.Code, CodeGlyph, "源代码"),
        (ProjectFileCategory.Config, ConfigGlyph, "配置文件"),
        (ProjectFileCategory.Script, ScriptGlyph, "脚本"),
        (ProjectFileCategory.Image, ImageGlyph, "图片"),
        (ProjectFileCategory.Pdf, PdfGlyph, "PDF 文档"),
        (ProjectFileCategory.Document, DocumentGlyph, "Office 文档"),
        (ProjectFileCategory.Spreadsheet, SpreadsheetGlyph, "表格"),
        (ProjectFileCategory.Presentation, PresentationGlyph, "演示文稿"),
        (ProjectFileCategory.Archive, ArchiveGlyph, "压缩包"),
        (ProjectFileCategory.Font, FontGlyph, "字体"),
        (ProjectFileCategory.Binary, BinaryGlyph, "程序或二进制文件"),
        (ProjectFileCategory.Link, LinkGlyph, "链接或快捷方式"),
        (ProjectFileCategory.Unavailable, UnavailableGlyph, "不可访问"),
        (ProjectFileCategory.LoadMore, LoadMoreGlyph, "显示更多"),
        (ProjectFileCategory.Unknown, UnknownGlyph, "未知类型")
    };

    /// <summary>
    /// Category table used by the tree. Exposed so tests can assert that every
    /// category has a distinct glyph and that no category is missing.
    /// </summary>
    public static IReadOnlyList<(ProjectFileCategory Category, string Glyph, string Label)> Visuals => EntryVisuals;

    /// <summary>
    /// Extension rules, evaluated in order. The first matching rule wins, so more
    /// specific groups must be listed before broader ones.
    /// </summary>
    private static readonly (ProjectFileCategory Category, HashSet<string> Extensions)[] ExtensionRules =
    {
        (ProjectFileCategory.Markdown, BuildExtensions(".md", ".markdown", ".mdown", ".mkd")),
        (ProjectFileCategory.Script, BuildExtensions(
            ".ps1", ".psm1", ".psd1", ".sh", ".bash", ".zsh", ".fish", ".bat", ".cmd",
            ".vbs", ".vbe", ".wsf", ".wsh", ".hta")),
        (ProjectFileCategory.Spreadsheet, BuildExtensions(
            ".xls", ".xlsx", ".xlsm", ".xlsb", ".ods", ".csv", ".tsv")),
        (ProjectFileCategory.Presentation, BuildExtensions(
            ".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".odp", ".key")),
        (ProjectFileCategory.Document, BuildExtensions(
            ".doc", ".docx", ".docm", ".dot", ".dotx", ".rtf", ".odt", ".pages", ".wps")),
        (ProjectFileCategory.Pdf, BuildExtensions(".pdf")),
        (ProjectFileCategory.Image, BuildExtensions(
            ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".bmp", ".gif", ".webp", ".tif", ".tiff",
            ".ico", ".svg")),
        (ProjectFileCategory.Archive, BuildExtensions(
            ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".lz",
            ".cab", ".jar", ".war", ".apk", ".nupkg", ".vsix")),
        (ProjectFileCategory.Font, BuildExtensions(
            ".ttf", ".otf", ".ttc", ".woff", ".woff2", ".eot", ".fon")),
        (ProjectFileCategory.Config, BuildExtensions(
            ".json", ".jsonc", ".json5", ".xml", ".xsd", ".xsl", ".yml", ".yaml", ".toml",
            ".ini", ".cfg", ".conf", ".properties", ".config", ".resx", ".csproj", ".vbproj",
            ".fsproj", ".props", ".targets", ".sln", ".slnx", ".gradle", ".gitignore",
            ".gitattributes", ".editorconfig", ".env", ".plist")),
        (ProjectFileCategory.Code, BuildExtensions(
            ".cs", ".csx", ".fs", ".fsx", ".fsi", ".vb", ".java", ".kt", ".kts", ".scala",
            ".groovy", ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts", ".vue",
            ".svelte", ".html", ".htm", ".xhtml", ".css", ".scss", ".sass", ".less", ".py",
            ".pyw", ".rb", ".php", ".go", ".rs", ".swift", ".m", ".mm", ".c", ".h", ".cc",
            ".cpp", ".cxx", ".hpp", ".hxx", ".hh", ".sql", ".graphql", ".gql", ".dart", ".lua",
            ".pl", ".pm", ".r", ".asm", ".s", ".ipynb", ".razor", ".cshtml", ".proto")),
        (ProjectFileCategory.PlainText, BuildExtensions(".txt", ".text", ".log", ".nfo", ".me")),
        (ProjectFileCategory.Binary, BuildExtensions(
            ".exe", ".com", ".scr", ".msi", ".msix", ".appx", ".msixbundle", ".dll", ".sys",
            ".drv", ".ocx", ".cpl", ".bin", ".iso", ".img", ".vhd", ".vhdx", ".dat", ".so",
            ".dylib", ".class", ".pdb", ".winmd"))
    };

    /// <summary>Categories the tree can show for a real filesystem entry.</summary>
    public static ProjectFileCategory Classify(ProjectFileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Kind switch
        {
            ProjectFileEntryKind.Directory => ProjectFileCategory.Directory,
            ProjectFileEntryKind.Link => ProjectFileCategory.Link,
            ProjectFileEntryKind.Unavailable => ProjectFileCategory.Unavailable,
            ProjectFileEntryKind.LoadMore => ProjectFileCategory.LoadMore,
            _ => ClassifyByName(entry.Name)
        };
    }

    /// <summary>Extension-only classification, independent of the access policy.</summary>
    public static ProjectFileCategory ClassifyByName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var extension = Path.GetExtension(name);
        if (extension.Length <= 1) return ProjectFileCategory.Unknown;
        foreach (var (category, extensions) in ExtensionRules)
        {
            if (extensions.Contains(extension)) return category;
        }

        return ProjectFileCategory.Unknown;
    }

    public static string ResolveGlyph(ProjectFileEntry entry) => ResolveGlyph(Classify(entry));

    public static string ResolveGlyph(ProjectFileCategory category)
    {
        foreach (var (candidate, glyph, _) in EntryVisuals)
        {
            if (candidate == category) return glyph;
        }

        return UnknownGlyph;
    }

    public static string ResolveCategoryLabel(ProjectFileEntry entry) => ResolveCategoryLabel(Classify(entry));

    public static string ResolveCategoryLabel(ProjectFileCategory category)
    {
        foreach (var (candidate, _, label) in EntryVisuals)
        {
            if (candidate == category) return label;
        }

        return "未知类型";
    }

    /// <summary>
    /// Screen-reader text for one node. Entries that already carry a status keep
    /// their existing text; plain files and directories gain their category.
    /// </summary>
    public static string ResolveAccessibleName(ProjectFileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind == ProjectFileEntryKind.LoadMore) return entry.Name;
        if (!string.IsNullOrEmpty(entry.Status)) return entry.Name + "，" + entry.Status;
        return entry.Name + "，" + ResolveCategoryLabel(Classify(entry));
    }

    /// <summary>Human-readable byte size; negative input means "unknown".</summary>
    public static string FormatFileSize(long bytes)
    {
        if (bytes < 0) return "未知";
        if (bytes < 1024) return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
        string[] units = { "KB", "MB", "GB", "TB", "PB" };
        double value = bytes;
        var unit = -1;
        do
        {
            value /= 1024d;
            unit++;
        }
        while (value >= 1024d && unit < units.Length - 1);
        return string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", value, units[unit]);
    }

    private static HashSet<string> BuildExtensions(params string[] extensions) =>
        new(extensions, StringComparer.OrdinalIgnoreCase);
}
