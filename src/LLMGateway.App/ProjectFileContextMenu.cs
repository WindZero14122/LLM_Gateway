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
    LoadMore,
    NewFile,
    NewFolder,
    Rename,
    Cut,
    Copy,
    Paste,
    Duplicate,
    Delete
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
    bool IsSeparator = false,
    string? ShortcutText = null)
{
    public static ProjectFileMenuItem Separator { get; } = new(null, string.Empty, string.Empty, false, null, true);
}

/// <summary>
/// Node facts the menu planner needs but cannot derive from the entry alone.
/// </summary>
public sealed record ProjectFileMenuContext(
    bool CanExpand,
    bool CanCollapse,
    bool CanPaste = false)
{
    public static ProjectFileMenuContext None { get; } = new(false, false);
}

/// <summary>
/// Builds the file tree context menu for one entry or the empty root area.
/// Platform-neutral on purpose so tests can link it; the page only maps the
/// returned rows onto MenuFlyoutItem. Every command must be re-validated
/// against ProjectPathPolicy / ProjectFileOperations on click.
/// </summary>
public static class ProjectFileContextMenu
{
    private const string LinkReason = "链接或快捷方式，暂不支持打开、预览或修改。";
    private const string UnavailableReason = "当前无法访问此项。";
    private const string OpenNotAllowedReason = "暂不支持直接打开此类型文件，可复制路径或在资源管理器中定位。";
    private const string NoPreviewReason = "暂不支持预览此类型文件。";
    private const string NoPreviewWithDefaultAppReason = "暂不支持预览此类型文件，可用默认应用打开。";
    private const string NothingToPasteReason = "剪贴板中没有待粘贴的文件或文件夹。";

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

    public static IReadOnlyList<ProjectFileMenuItem> BuildMultiSelectionMenu(IReadOnlyList<ProjectFileEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var mutableCount = entries.Count(e => e.Kind is ProjectFileEntryKind.File or ProjectFileEntryKind.Directory);
        var fullPathCount = entries.Count(e => e.Kind is ProjectFileEntryKind.File or ProjectFileEntryKind.Directory);
        var relativePathCount = entries.Count(e => e.Kind != ProjectFileEntryKind.LoadMore);

        return new[]
        {
            new ProjectFileMenuItem(
                ProjectFileMenuCommand.Cut,
                $"剪切 ({mutableCount} 项)",
                ProjectFileVisuals.CutGlyph,
                mutableCount > 0,
                mutableCount > 0 ? null : "所选项中没有可剪切的文件或文件夹。",
                ShortcutText: "Ctrl+X"),
            new ProjectFileMenuItem(
                ProjectFileMenuCommand.Copy,
                $"复制 ({mutableCount} 项)",
                ProjectFileVisuals.CopyGlyph,
                mutableCount > 0,
                mutableCount > 0 ? null : "所选项中没有可复制的文件或文件夹。",
                ShortcutText: "Ctrl+C"),
            new ProjectFileMenuItem(
                ProjectFileMenuCommand.Duplicate,
                $"创建副本 ({mutableCount} 项)",
                ProjectFileVisuals.DuplicateGlyph,
                mutableCount > 0,
                mutableCount > 0 ? null : "所选项中没有可创建副本的文件或文件夹。",
                ShortcutText: "Ctrl+D"),
            new ProjectFileMenuItem(
                ProjectFileMenuCommand.Delete,
                $"删除 ({mutableCount} 项)",
                ProjectFileVisuals.DeleteGlyph,
                mutableCount > 0,
                mutableCount > 0 ? null : "所选项中没有可删除的文件或文件夹。",
                ShortcutText: "Del"),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(
                ProjectFileMenuCommand.CopyFullPath,
                $"复制完整路径 ({fullPathCount} 项)",
                ProjectFileVisuals.CopyGlyph,
                fullPathCount > 0,
                fullPathCount > 0 ? null : "所选项不支持复制完整路径。",
                ShortcutText: "Ctrl+Shift+C"),
            new ProjectFileMenuItem(
                ProjectFileMenuCommand.CopyRelativePath,
                $"复制相对路径 ({relativePathCount} 项)",
                ProjectFileVisuals.CopyGlyph,
                relativePathCount > 0,
                relativePathCount > 0 ? null : "所选项不支持复制相对路径。",
                ShortcutText: "Ctrl+Alt+C")
        };
    }

    public static IReadOnlyList<ProjectFileMenuItem> BuildRootMenu(ProjectFileMenuContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new[]
        {
            new ProjectFileMenuItem(ProjectFileMenuCommand.NewFile, "新建文件", ProjectFileVisuals.NewFileGlyph, true, ShortcutText: "Ctrl+N"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.NewFolder, "新建文件夹", ProjectFileVisuals.NewFolderGlyph, true, ShortcutText: "Ctrl+Shift+N"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Paste, "粘贴", ProjectFileVisuals.PasteGlyph,
                context.CanPaste, context.CanPaste ? null : NothingToPasteReason, ShortcutText: "Ctrl+V"),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.OpenContainingFolder, "在资源管理器中打开",
                ProjectFileVisuals.OpenFolderGlyph, true),
            new ProjectFileMenuItem(ProjectFileMenuCommand.RefreshDirectory, "刷新列表",
                ProjectFileVisuals.RefreshGlyph, true, ShortcutText: "F5")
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
            new ProjectFileMenuItem(ProjectFileMenuCommand.NewFile, "新建文件", ProjectFileVisuals.NewFileGlyph, true, ShortcutText: "Ctrl+N"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.NewFolder, "新建文件夹", ProjectFileVisuals.NewFolderGlyph, true, ShortcutText: "Ctrl+Shift+N"),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.Rename, "重命名", ProjectFileVisuals.RenameGlyph, true, ShortcutText: "F2"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Cut, "剪切", ProjectFileVisuals.CutGlyph, true, ShortcutText: "Ctrl+X"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Copy, "复制", ProjectFileVisuals.CopyGlyph, true, ShortcutText: "Ctrl+C"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Paste, "粘贴", ProjectFileVisuals.PasteGlyph,
                context.CanPaste, context.CanPaste ? null : NothingToPasteReason, ShortcutText: "Ctrl+V"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Duplicate, "创建副本", ProjectFileVisuals.DuplicateGlyph, true, ShortcutText: "Ctrl+D"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Delete, "删除", ProjectFileVisuals.DeleteGlyph, true, ShortcutText: "Del"),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.OpenContainingFolder, "在资源管理器中打开",
                ProjectFileVisuals.OpenFolderGlyph, true),
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyFullPath, "复制完整路径", ProjectFileVisuals.CopyGlyph, true, ShortcutText: "Ctrl+Shift+C"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyRelativePath, "复制相对路径", ProjectFileVisuals.CopyGlyph, true, ShortcutText: "Ctrl+Alt+C"),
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
            new ProjectFileMenuItem(ProjectFileMenuCommand.Rename, "重命名", ProjectFileVisuals.RenameGlyph, true, ShortcutText: "F2"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Cut, "剪切", ProjectFileVisuals.CutGlyph, true, ShortcutText: "Ctrl+X"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Copy, "复制", ProjectFileVisuals.CopyGlyph, true, ShortcutText: "Ctrl+C"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Duplicate, "创建副本", ProjectFileVisuals.DuplicateGlyph, true, ShortcutText: "Ctrl+D"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.Delete, "删除", ProjectFileVisuals.DeleteGlyph, true, ShortcutText: "Del"),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyFullPath, "复制完整路径", ProjectFileVisuals.CopyGlyph, true, ShortcutText: "Ctrl+Shift+C"),
            new ProjectFileMenuItem(ProjectFileMenuCommand.CopyRelativePath, "复制相对路径", ProjectFileVisuals.CopyGlyph, true, ShortcutText: "Ctrl+Alt+C"),
            ProjectFileMenuItem.Separator,
            new ProjectFileMenuItem(ProjectFileMenuCommand.FileInfo, "文件信息", ProjectFileVisuals.InfoGlyph, true, ShortcutText: "Alt+Enter")
        };
    }

    private static IReadOnlyList<ProjectFileMenuItem> BuildLinkMenu() => new[]
    {
        new ProjectFileMenuItem(ProjectFileMenuCommand.CopyRelativePath, "复制相对路径", ProjectFileVisuals.CopyGlyph, true),
        ProjectFileMenuItem.Separator,
        new ProjectFileMenuItem(null, "链接或快捷方式不支持打开、预览或修改", string.Empty, false, LinkReason)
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
