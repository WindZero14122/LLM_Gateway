using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarFilesShortcutsTests
{
    private const int KeyBack = 8;
    private const int KeyEnter = 13;
    private const int KeyEscape = 27;
    private const int KeyLeft = 37;
    private const int KeyUp = 38;
    private const int KeyRight = 39;
    private const int KeyDown = 40;
    private const int KeyDelete = 46;
    private const int KeyA = 65;
    private const int KeyC = 67;
    private const int KeyD = 68;
    private const int KeyM = 77;
    private const int KeyN = 78;
    private const int KeyV = 86;
    private const int KeyX = 88;
    private const int KeyZ = 90;
    private const int KeyF2 = 113;
    private const int KeyF5 = 116;
    private const int KeyF6 = 117;

    [Fact]
    public void Tree_mode_resolves_all_supported_shortcuts()
    {
        Assert.Equal(SidebarFilesShortcutAction.RevealToolbar,
            SidebarFilesShortcuts.Resolve(KeyF6, false, false, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.RevealToolbar,
            SidebarFilesShortcuts.Resolve(KeyM, false, false, true, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.Escape,
            SidebarFilesShortcuts.Resolve(KeyEscape, false, false, false, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.Refresh,
            SidebarFilesShortcuts.Resolve(KeyF5, false, false, false, true, false, false, false, true, 0, true));
        Assert.Equal(SidebarFilesShortcutAction.NewFile,
            SidebarFilesShortcuts.Resolve(KeyN, true, false, false, true, false, false, false, false, 0, true));
        Assert.Equal(SidebarFilesShortcutAction.NewFolder,
            SidebarFilesShortcuts.Resolve(KeyN, true, true, false, true, false, false, false, true, 0, true));
        Assert.Equal(SidebarFilesShortcutAction.SelectAll,
            SidebarFilesShortcuts.Resolve(KeyA, true, false, false, true, false, false, false, true, 0, true));
        Assert.Equal(SidebarFilesShortcutAction.Paste,
            SidebarFilesShortcuts.Resolve(KeyV, true, false, false, true, false, false, false, true, 0, true));
        Assert.Equal(SidebarFilesShortcutAction.Cut,
            SidebarFilesShortcuts.Resolve(KeyX, true, false, false, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.Copy,
            SidebarFilesShortcuts.Resolve(KeyC, true, false, false, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.Duplicate,
            SidebarFilesShortcuts.Resolve(KeyD, true, false, false, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.CopyFullPath,
            SidebarFilesShortcuts.Resolve(KeyC, true, true, false, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.CopyRelativePath,
            SidebarFilesShortcuts.Resolve(KeyC, true, false, true, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.Rename,
            SidebarFilesShortcuts.Resolve(KeyF2, false, false, false, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.Delete,
            SidebarFilesShortcuts.Resolve(KeyDelete, false, false, false, true, false, false, false, true, 2, true));
        Assert.Equal(SidebarFilesShortcutAction.PermanentDelete,
            SidebarFilesShortcuts.Resolve(KeyDelete, false, true, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.FileInfo,
            SidebarFilesShortcuts.Resolve(KeyEnter, false, false, true, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.OpenOrInvoke,
            SidebarFilesShortcuts.Resolve(KeyEnter, false, false, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.ExpandOrFocusFirstChild,
            SidebarFilesShortcuts.Resolve(KeyRight, false, false, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.CollapseOrFocusParent,
            SidebarFilesShortcuts.Resolve(KeyLeft, false, false, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.FocusParentDirectory,
            SidebarFilesShortcuts.Resolve(KeyBack, false, false, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.FocusTree,
            SidebarFilesShortcuts.Resolve(KeyDown, false, false, false, true, false, false, false, false, 0, true));
        Assert.Equal(SidebarFilesShortcutAction.FocusTree,
            SidebarFilesShortcuts.Resolve(KeyUp, false, false, false, true, false, false, false, false, 0, true));
    }

    [Fact]
    public void Guards_preserve_element_marker_native_multi_select_preview_and_toolbar_focus()
    {
        // Element marker Ctrl+Shift+Z is never intercepted.
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyZ, true, true, false, true, false, false, false, true, 1, true));

        // Preview preserves Ctrl+A / Ctrl+C / Delete while supporting Alt+Left / Backspace / Escape.
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyA, true, false, false, true, true, false, false, false, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyC, true, false, false, true, true, false, false, false, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyDelete, false, false, false, true, true, false, false, false, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.NavigateBack,
            SidebarFilesShortcuts.Resolve(KeyLeft, false, false, true, true, true, false, false, false, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.NavigateBack,
            SidebarFilesShortcuts.Resolve(KeyBack, false, false, false, true, true, false, false, false, 1, true));

        // Focus in toolbar blocks tree shortcuts but keeps Escape and RevealToolbar.
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyDelete, false, false, false, true, false, true, true, false, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.Escape,
            SidebarFilesShortcuts.Resolve(KeyEscape, false, false, false, true, false, true, true, false, 1, true));

        // No active root blocks tree mutations.
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyN, true, false, false, false, false, false, false, true, 0, false));

        // Native ListView range/toggle selection keys pass through inside FileTree.
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyDown, false, true, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyUp, false, true, false, true, false, false, false, true, 1, true));
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyDown, true, false, false, true, false, false, false, true, 1, true));

        // Selection-dependent shortcuts are ignored when nothing is selected or rows are empty.
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyA, true, false, false, true, false, false, false, true, 0, false));
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyDelete, false, false, false, true, false, false, false, true, 0, true));
        Assert.Equal(SidebarFilesShortcutAction.None,
            SidebarFilesShortcuts.Resolve(KeyEnter, false, false, true, true, false, false, false, true, 2, true));
    }

    [Fact]
    public void Files_page_xaml_and_code_behind_wire_extended_selection_bar_and_batch_operations()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var filesXaml = File.ReadAllText(Path.Combine(appDir, "SidebarFilesPage.xaml"));
        var filesCode = File.ReadAllText(Path.Combine(appDir, "SidebarFilesPage.xaml.cs"));

        var doc = XDocument.Parse(filesXaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var fileTree = Assert.Single(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "FileTree");
        Assert.Equal("Extended", (string?)fileTree.Attribute("SelectionMode"));
        Assert.Equal("FileTree_SelectionChanged", (string?)fileTree.Attribute("SelectionChanged"));

        var names = doc.Descendants()
            .Select(el => (string?)el.Attribute(x + "Name"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("SelectionActionBar", names);
        Assert.Contains("SelectionCountText", names);
        Assert.Contains("SelectionCutButton", names);
        Assert.Contains("SelectionCopyButton", names);
        Assert.Contains("SelectionDeleteButton", names);
        Assert.Contains("SelectionClearButton", names);

        Assert.Contains("SidebarFilesShortcuts.Resolve(", filesCode, StringComparison.Ordinal);
        Assert.Contains("KeyboardAcceleratorTextOverride", filesCode, StringComparison.Ordinal);
        Assert.Contains("ProjectFileContextMenu.BuildMultiSelectionMenu(", filesCode, StringComparison.Ordinal);
        Assert.Contains("ProjectFileOperations.DeleteBatch(", filesCode, StringComparison.Ordinal);
        Assert.Contains("ProjectFileOperations.MoveBatch(", filesCode, StringComparison.Ordinal);
        Assert.Contains("ProjectFileOperations.CopyBatch(", filesCode, StringComparison.Ordinal);
        Assert.Contains("ProjectFileOperations.DuplicateBatch(", filesCode, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }
        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
