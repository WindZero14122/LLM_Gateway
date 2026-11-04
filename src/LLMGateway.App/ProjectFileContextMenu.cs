namespace LLMGateway.App;

/// <summary>One command offered by the file tree context menu.</summary>
public enum ProjectFileMenuCommand
{
    Open,
    Preview,
    Reveal,
    OpenContainingFolder,
    CopyFullPath,
    CopyRelativePath,
    Expand,
    Collapse,
    RefreshDirectory,
    FileInfo,
    LoadMore
}

/// <summary>
/// A context-menu entry. Separators are represented as a disabled command-less
/// row so the whole menu stays a single flat, testable list.
/// </summary>
public sealed record ProjectFileMenuItem(
    ProjectFileMenuCommand? Command,
    string Text,
    string Glyph,
    bool IsEnabled,
    string? DisabledReason = null,
    bool IsSeparator = false)
{
    public static ProjectFileMenuItem Separator { get; } = new(null, string.Empty, string.Empty, false, null, true);
}

/// <summary>
/// Node facts the menu planner needs but cannot derive from the entry alone.
/// </summary>
public sealed record ProjectFileMenuContext(
    bool CanExpand,
    bool CanCollapse)
{
    public static ProjectFileMenuContext None { get; } = new(false, false);
}

/// <summary>
/// Builds the file tree context menu for one entry. Platform-neutral on purpose
/// so tests can link it; the page only maps the returned rows onto MenuFlyoutItem.
/// Nothing here mutates the filesystem: the menu is read-only by contract, and
/// open/reveal commands must be re-validated against the access policy on click.
/// </summary>
public static class ProjectFileContextMenu
{
    private const string LinkReason = "链接或重解析点，暂不支持打开或预览。";
    private const string UnavailableReason = "该条目当前不可访问。";
    private const string OpenNotAllowedReason = "该类型不在允许直接打开的范围，可复制路径或在资源管理器中定位。";
    private const string NoPreviewReason = "该文件类型暂不支持内置预览，可使用默认应用打开。";

    public static IReadOnlyList<ProjectFileMenuItem> Build(ProjectFileEntry entry, ProjectFileMenuContext context)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(context);
        return entry.Kind switch
        {
            ProjectFileEntryKind.Directory => BuildDirectoryMenu(context),
            ProjectFileEntryKind.Link => BuildLinkMenu(),
            ProjectFileEntryKind.Unavailable => BuildUnavailableMenu(entry),
            ProjectFileEntryKind.LoadMore => BuildLoadMoreMenu(),
            _ => BuildFileMenu(entry)
        };
    }

    private static IReadOnlyList<ProjectFileMenuItem> BuildDirectoryMenu(ProjectFileMenuContext context)
    {
        return new[]
        {
            new ProjectFileMenuItem(ProjectFileMenuCommand.Expand, "展开", ProjectFileVisuals.ExpandGlyph,
                context.CanExpand, context.CanExpand ? null : "该目录已展开或没有可展开的子项。"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Collapse, "折叠", ProjectFileVisuals.CollapseGlyph,
                context.CanCollapse, context.CanCollapse ? null : "该目录当前未展开。"),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.OpenContainingFolder, "在资源管理器中打开",
                ProjectFileVisuals.OpenFolderGlyph, true),
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyFullPath, "复制完整路径", ProjectFileVisuals.CopyGlyph, true),
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyRelativePath, "复制相对路径", ProjectFileVisuals.CopyGlyph, true),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.RefreshDirectory, "刷新此目录",
                ProjectFileVisuals.RefreshGlyph, true)
        };
    }

    private static IReadOnlyList<ProjectFileMenuItem> BuildFileMenu(ProjectFileEntry entry)
    {
        var isExecutable = ProjectFileAccessPolicy.IsExecutableFile(entry.Name);
        var canOpenExternally = ProjectFileAccessPolicy.CanOpenExternally(entry.Name);
        // Preview support mirrors LocalProjectFileSource.ReadPreview: markdown,
        // text and image files have an in-app surface, everything else does not.
        var canPreview = ProjectFileAccessPolicy.IsMarkdownFile(entry.Name) ||
                         ProjectFileAccessPolicy.IsTextFile(entry.Name) ||
                         ProjectFileAccessPolicy.IsImageFile(entry.Name);
        var openLabel = isExecutable ? "运行" : "打开";
        var canOpen = isExecutable || canOpenExternally;
        var openDisabledReason = canOpen ? null : OpenNotAllowedReason;

        return new[]
        {
            new ProjectFileMenuItem(ProjectFileMenuCommand.Open, openLabel, ProjectFileVisuals.OpenGlyph,
                canOpen, openDisabledReason),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Preview, "预览", ProjectFileVisuals.ViewGlyph,
                canPreview, canPreview ? null : NoPreviewReason),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Reveal, "在资源管理器中定位",
                ProjectFileVisuals.OpenFolderGlyph, true),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyFullPath, "复制完整路径", ProjectFileVisuals.CopyGlyph, true),
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyRelativePath, "复制相对路径", ProjectFileVisuals.CopyGlyph, true),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.FileInfo, "文件信息", ProjectFileVisuals.InfoGlyph, true)
        };
    }

    private static IReadOnlyList<ProjectFileMenuItem> BuildLinkMenu() => new[]
    {
        new ProjectFileMenuItem(ProjectFileMenuCommand.CopyRelativePath, "复制相对路径", ProjectFileVisuals.CopyGlyph, true),
        ProjectFileMenuItem.Separator,
        new ProjectFileMenuItem(null, "链接条目不支持打开或预览", string.Empty, false, LinkReason)
    };

    private static IReadOnlyList<ProjectFileMenuItem> BuildUnavailableMenu(ProjectFileEntry entry) => new[]
    {
        new ProjectFileMenuItem(null, "该条目当前不可访问", string.Empty, false,
            string.IsNullOrWhiteSpace(entry.Status) ? UnavailableReason : entry.Status)
    };

    private static IReadOnlyList<ProjectFileMenuItem> BuildLoadMoreMenu() => new[]
    {
        new ProjectFileMenuItem(ProjectFileMenuCommand.LoadMore, "加载更多", ProjectFileVisuals.LoadMoreGlyph, true)
    };
}
