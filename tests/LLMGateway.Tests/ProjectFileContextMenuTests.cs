using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ProjectFileContextMenuTests
{
    private static ProjectFileEntry File(string name) =>
        new(name, name, ProjectFileEntryKind.File, 1, null, null);

    private static ProjectFileEntry Directory(string name) =>
        new(name, name, ProjectFileEntryKind.Directory, null, null, null);

    private static ProjectFileMenuItem Item(IReadOnlyList<ProjectFileMenuItem> items, ProjectFileMenuCommand command) =>
        Assert.Single(items, item => item.Command == command);

    [Fact]
    public void File_menu_offers_expected_commands_in_a_stable_order()
    {
        var items = ProjectFileContextMenu.Build(File("app.cs"), ProjectFileMenuContext.None);
        var commands = items.Where(item => item.Command is not null).Select(item => item.Command!.Value).ToArray();

        Assert.Equal(new[]
        {
            ProjectFileMenuCommand.Open,
            ProjectFileMenuCommand.Preview,
            ProjectFileMenuCommand.Reveal,
            ProjectFileMenuCommand.Rename,
            ProjectFileMenuCommand.Cut,
            ProjectFileMenuCommand.Copy,
            ProjectFileMenuCommand.Duplicate,
            ProjectFileMenuCommand.Delete,
            ProjectFileMenuCommand.CopyFullPath,
            ProjectFileMenuCommand.CopyRelativePath,
            ProjectFileMenuCommand.FileInfo
        }, commands);
        Assert.DoesNotContain(items, item => item.Command is ProjectFileMenuCommand.RefreshDirectory);
    }

    [Fact]
    public void Root_menu_offers_create_paste_open_and_refresh_commands()
    {
        var withoutPaste = ProjectFileContextMenu.BuildRootMenu(new ProjectFileMenuContext(false, false, CanPaste: false));
        Assert.True(Item(withoutPaste, ProjectFileMenuCommand.NewFile).IsEnabled);
        Assert.True(Item(withoutPaste, ProjectFileMenuCommand.NewFolder).IsEnabled);
        var disabledPaste = Item(withoutPaste, ProjectFileMenuCommand.Paste);
        Assert.False(disabledPaste.IsEnabled);
        Assert.False(string.IsNullOrWhiteSpace(disabledPaste.DisabledReason));
        Assert.True(Item(withoutPaste, ProjectFileMenuCommand.OpenContainingFolder).IsEnabled);
        Assert.True(Item(withoutPaste, ProjectFileMenuCommand.RefreshDirectory).IsEnabled);

        var withPaste = ProjectFileContextMenu.BuildRootMenu(new ProjectFileMenuContext(false, false, CanPaste: true));
        Assert.True(Item(withPaste, ProjectFileMenuCommand.Paste).IsEnabled);
        Assert.Null(Item(withPaste, ProjectFileMenuCommand.Paste).DisabledReason);
    }

    [Fact]
    public void Link_and_unavailable_menus_never_offer_mutating_commands()
    {
        var mutating = new[]
        {
            ProjectFileMenuCommand.NewFile,
            ProjectFileMenuCommand.NewFolder,
            ProjectFileMenuCommand.Rename,
            ProjectFileMenuCommand.Cut,
            ProjectFileMenuCommand.Copy,
            ProjectFileMenuCommand.Paste,
            ProjectFileMenuCommand.Duplicate,
            ProjectFileMenuCommand.Delete
        };
        foreach (var entry in new[]
                 {
                     new ProjectFileEntry("link", "link", ProjectFileEntryKind.Link, null, null, "链接"),
                     new ProjectFileEntry("gone", "gone", ProjectFileEntryKind.Unavailable, null, null, "不可访问")
                 })
        {
            var items = ProjectFileContextMenu.Build(entry, new ProjectFileMenuContext(true, true, CanPaste: true));
            Assert.DoesNotContain(items, item => item.Command is { } cmd && mutating.Contains(cmd));
        }
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("README.md")]
    [InlineData("logo.png")]
    public void Previewable_files_allow_preview_and_open(string name)
    {
        var items = ProjectFileContextMenu.Build(File(name), ProjectFileMenuContext.None);
        var preview = Item(items, ProjectFileMenuCommand.Preview);
        var open = Item(items, ProjectFileMenuCommand.Open);
        Assert.True(preview.IsEnabled);
        Assert.Equal("预览", preview.Text);
        Assert.True(open.IsEnabled);
        Assert.Equal("用默认应用打开", open.Text);
        Assert.Null(open.DisabledReason);
        Assert.Single(items, item => item.Text == "用默认应用打开");
    }

    [Theory]
    [InlineData("paper.PDF")]
    [InlineData("release.zip")]
    public void Files_without_a_preview_can_still_open_in_the_default_application(string name)
    {
        var items = ProjectFileContextMenu.Build(File(name), ProjectFileMenuContext.None);
        var open = Item(items, ProjectFileMenuCommand.Open);
        var preview = Item(items, ProjectFileMenuCommand.Preview);
        Assert.True(open.IsEnabled);
        Assert.Equal("用默认应用打开", open.Text);
        Assert.False(preview.IsEnabled);
        Assert.Equal("暂不支持预览此类型文件，可用默认应用打开。", preview.DisabledReason);
        Assert.Single(items, item => item.Text == "用默认应用打开");
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("core.dll")]
    public void Non_previewable_files_do_not_suggest_an_unavailable_default_app(string name)
    {
        var preview = Item(ProjectFileContextMenu.Build(File(name), ProjectFileMenuContext.None),
            ProjectFileMenuCommand.Preview);
        Assert.False(preview.IsEnabled);
        Assert.Equal("暂不支持预览此类型文件。", preview.DisabledReason);
    }

    [Theory]
    [InlineData("build.ps1")]
    [InlineData("deploy.bat")]
    [InlineData("installer.msi")]
    [InlineData("external.url")]
    [InlineData("Dockerfile")]
    public void Shell_blocked_or_unlisted_types_disable_open_but_keep_reveal_and_copy(string name)
    {
        var items = ProjectFileContextMenu.Build(File(name), ProjectFileMenuContext.None);
        var open = Item(items, ProjectFileMenuCommand.Open);
        Assert.False(open.IsEnabled);
        Assert.Equal("打开", open.Text);
        Assert.DoesNotContain(items, item => item.Text == "用默认应用打开");
        Assert.False(string.IsNullOrWhiteSpace(open.DisabledReason));
        Assert.True(Item(items, ProjectFileMenuCommand.Reveal).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.CopyFullPath).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.CopyRelativePath).IsEnabled);
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("APP.EXE")]
    public void Executable_files_offer_run_command_in_context_menu(string name)
    {
        var items = ProjectFileContextMenu.Build(File(name), ProjectFileMenuContext.None);
        var open = Item(items, ProjectFileMenuCommand.Open);
        Assert.True(open.IsEnabled);
        Assert.Equal("运行", open.Text);
        Assert.Null(open.DisabledReason);
        Assert.DoesNotContain(items, item => item.Text == "用默认应用打开");
        Assert.True(Item(items, ProjectFileMenuCommand.Reveal).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.CopyFullPath).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.CopyRelativePath).IsEnabled);
    }

    [Theory]
    [InlineData("script.py")]
    [InlineData("script.rb")]
    [InlineData("script.php")]
    [InlineData("script.fsx")]
    [InlineData("script.mjs")]
    [InlineData("script.groovy")]
    public void Interpreter_scripts_keep_read_only_preview_but_cannot_be_launched(string name)
    {
        var items = ProjectFileContextMenu.Build(File(name), ProjectFileMenuContext.None);
        Assert.True(Item(items, ProjectFileMenuCommand.Preview).IsEnabled);
        Assert.False(Item(items, ProjectFileMenuCommand.Open).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.Reveal).IsEnabled);
    }

    [Fact]
    public void Script_files_still_offer_preview_even_though_open_is_blocked()
    {
        // Preview support and shell-open permission are independent sets.
        var items = ProjectFileContextMenu.Build(File("build.ps1"), ProjectFileMenuContext.None);
        Assert.True(Item(items, ProjectFileMenuCommand.Preview).IsEnabled);
        Assert.False(Item(items, ProjectFileMenuCommand.Open).IsEnabled);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, true, true)]
    public void Directory_menu_availability_follows_expansion_state(
        bool canExpand, bool canCollapse, bool expandEnabled, bool collapseEnabled)
    {
        var items = ProjectFileContextMenu.Build(Directory("src"), new ProjectFileMenuContext(canExpand, canCollapse));
        var expand = Item(items, ProjectFileMenuCommand.Expand);
        var collapse = Item(items, ProjectFileMenuCommand.Collapse);

        Assert.Equal(expandEnabled, expand.IsEnabled);
        Assert.Equal(collapseEnabled, collapse.IsEnabled);
        if (!expandEnabled) Assert.False(string.IsNullOrWhiteSpace(expand.DisabledReason));
        if (!collapseEnabled) Assert.False(string.IsNullOrWhiteSpace(collapse.DisabledReason));
    }

    [Fact]
    public void Directory_menu_offers_file_management_shell_and_refresh_actions()
    {
        var items = ProjectFileContextMenu.Build(Directory("src"), new ProjectFileMenuContext(true, false, CanPaste: true));
        var open = Item(items, ProjectFileMenuCommand.OpenContainingFolder);
        Assert.True(open.IsEnabled);
        Assert.Equal("在资源管理器中打开", open.Text);
        Assert.DoesNotContain(items, item => item.Text == "用默认应用打开");
        Assert.True(Item(items, ProjectFileMenuCommand.NewFile).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.NewFolder).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.Rename).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.Cut).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.Copy).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.Paste).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.Duplicate).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.Delete).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.RefreshDirectory).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.CopyFullPath).IsEnabled);
        Assert.True(Item(items, ProjectFileMenuCommand.CopyRelativePath).IsEnabled);

        var noPaste = ProjectFileContextMenu.Build(Directory("src"), new ProjectFileMenuContext(true, false, CanPaste: false));
        Assert.False(Item(noPaste, ProjectFileMenuCommand.Paste).IsEnabled);
    }

    [Fact]
    public void Directory_menu_does_not_offer_file_only_commands()
    {
        var items = ProjectFileContextMenu.Build(Directory("src"), new ProjectFileMenuContext(true, false));
        Assert.DoesNotContain(items, item => item.Command == ProjectFileMenuCommand.Open);
        Assert.DoesNotContain(items, item => item.Command == ProjectFileMenuCommand.Preview);
        Assert.DoesNotContain(items, item => item.Command == ProjectFileMenuCommand.FileInfo);
    }

    [Fact]
    public void Link_entries_only_allow_copying_the_relative_path()
    {
        var link = new ProjectFileEntry("alias", "alias", ProjectFileEntryKind.Link, null, null, "链接或重解析点");
        var items = ProjectFileContextMenu.Build(link, ProjectFileMenuContext.None);

        Assert.True(Item(items, ProjectFileMenuCommand.CopyRelativePath).IsEnabled);
        Assert.DoesNotContain(items, item => item.Command == ProjectFileMenuCommand.Open);
        Assert.DoesNotContain(items, item => item.Command == ProjectFileMenuCommand.Preview);
        Assert.DoesNotContain(items, item => item.Command == ProjectFileMenuCommand.Reveal);
        Assert.DoesNotContain(items, item => item.Text == "用默认应用打开");
        Assert.Contains(items, item => !item.IsEnabled && !string.IsNullOrWhiteSpace(item.DisabledReason));
    }

    [Fact]
    public void Unavailable_entries_are_fully_disabled_and_explain_the_status()
    {
        var entry = new ProjectFileEntry("gone", "gone", ProjectFileEntryKind.Unavailable, null, null, "条目不可访问：访问被拒绝");
        var items = ProjectFileContextMenu.Build(entry, ProjectFileMenuContext.None);

        Assert.All(items, item => Assert.False(item.IsEnabled));
        Assert.DoesNotContain(items, item => item.Command is not null);
        Assert.Contains(items, item => item.DisabledReason == entry.Status);
    }

    [Fact]
    public void Load_more_entries_map_to_the_load_command()
    {
        var entry = new ProjectFileEntry("src", "显示更多（还有 5 项）", ProjectFileEntryKind.LoadMore, null, null, null);
        var items = ProjectFileContextMenu.Build(entry, ProjectFileMenuContext.None);

        var only = Assert.Single(items);
        Assert.Equal(ProjectFileMenuCommand.LoadMore, only.Command);
        Assert.True(only.IsEnabled);
    }

    [Fact]
    public void Menu_entries_are_never_both_a_separator_and_a_command()
    {
        foreach (var entry in new[] { File("a.cs"), Directory("src"),
                     new ProjectFileEntry("l", "l", ProjectFileEntryKind.Link, null, null, null),
                     new ProjectFileEntry("u", "u", ProjectFileEntryKind.Unavailable, null, null, null) })
        {
            foreach (var item in ProjectFileContextMenu.Build(entry, new ProjectFileMenuContext(true, true)))
            {
                if (item.IsSeparator) Assert.Null(item.Command);
                else Assert.False(string.IsNullOrWhiteSpace(item.Text));
            }
        }
    }
}
