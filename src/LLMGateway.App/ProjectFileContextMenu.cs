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
    private const string LinkReason = "链接或快捷方式，暂不支持打开或预览。";
    private const string UnavailableReason = "当前无法访问此项。";
    private const string OpenNotAllowedReason = "暂不支持直接打开此类型文件，可复制路径或在资源管理器中定位。";
    private const string NoPreviewReason = "暂不支持预览此类型文件。";
    private const string NoPreviewWithDefaultAppReason = "暂不支持预览此类型文件，可用默认应用打开。";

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
                context.CanExpand, context.CanExpand ? null : "已展开或没有子项。"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Collapse, "折叠", ProjectFileVisuals.CollapseGlyph,
                context.CanCollapse, context.CanCollapse ? null : "当前未展开。"),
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
        var openLabel = isExecutable
            ? "运行"
            : canOpenExternally ? "用默认应用打开" : "打开";
        var canOpen = isExecutable || canOpenExternally;
        var openDisabledReason = canOpen ? null : OpenNotAllowedReason;
        var previewDisabledReason = canOpenExternally ? NoPreviewWithDefaultAppReason : NoPreviewReason;

        return new[]
        {
            new ProjectFileMenuItem(ProjectFileMenuCommand.Open, openLabel, ProjectFileVisuals.OpenGlyph,
                canOpen, openDisabledReason),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Preview, "预览", ProjectFileVisuals.ViewGlyph,
                canPreview, canPreview ? null : previewDisabledReason),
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
        new ProjectFileMenuItem(null, "链接或快捷方式不支持打开或预览", string.Empty, false, LinkReason)
    };

    private static IReadOnlyList<ProjectFileMenuItem> BuildUnavailableMenu(ProjectFileEntry entry) => new[]
    {
        new ProjectFileMenuItem(null, "当前无法访问", string.Empty, false,
            string.IsNullOrWhiteSpace(entry.Status) ? UnavailableReason : entry.Status)
    };

    private static IReadOnlyList<ProjectFileMenuItem> BuildLoadMoreMenu() => new[]
    {
        new ProjectFileMenuItem(ProjectFileMenuCommand.LoadMore, "加载更多", ProjectFileVisuals.LoadMoreGlyph, true)
    };
}
