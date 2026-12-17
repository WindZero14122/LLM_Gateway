using System.Xml.Linq;
using LLMGateway.App;
using LLMGateway.Core.Inspirations;

namespace LLMGateway.Tests;

public sealed class ProjectCatalogUiLogicTests
{
    [Fact]
    public void Create_mode_requires_at_least_one_folder_and_assigns_null_ids_for_new_bindings()
    {
        var state = ProjectCatalogEditorState.FromNew("Gateway");
        Assert.True(state.IsCreateMode);
        Assert.False(state.Validate(out var error));
        Assert.Contains("至少", error);

        var rootA = Path.Combine(Path.GetTempPath(), "llmgw-ui-a");
        var rootB = Path.Combine(Path.GetTempPath(), "llmgw-ui-b");
        Assert.True(state.TryAddFolder(rootA, out _));
        Assert.False(state.TryAddFolder(rootA + Path.DirectorySeparatorChar, out var duplicateError));
        Assert.Contains("已在", duplicateError);
        Assert.True(state.TryAddFolder(rootB, out _));
        Assert.True(state.Validate(out _));

        Assert.Equal([Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootA)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootB))], state.BuildCreatePaths());
        Assert.All(state.Folders, folder => Assert.Null(folder.Id));
    }

    [Fact]
    public void Edit_mode_preserves_stable_folder_ids_on_replace_reorder_and_allows_zero_folders()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "llmgw-edit-a");
        var dirB = Path.Combine(Path.GetTempPath(), "llmgw-edit-b");
        var dirC = Path.Combine(Path.GetTempPath(), "llmgw-edit-c");
        var project = new InspirationProject("proj-1", "Gateway", dirA, DateTime.UtcNow, 0)
        {
            CatalogRevision = 4,
            Folders =
            [
                new InspirationProjectFolder("bind-1", dirA),
                new InspirationProjectFolder("bind-2", dirB)
            ]
        };

        var state = ProjectCatalogEditorState.FromExisting(project);
        Assert.False(state.IsCreateMode);
        Assert.Equal(4, state.ExpectedRevision);

        Assert.True(state.TryReplaceFolder(1, dirC, out _));
        Assert.Equal("bind-2", state.Folders[1].Id);
        Assert.Equal(Path.GetFullPath(dirC), state.Folders[1].FolderPath);

        Assert.True(state.TrySetPrimary(1));
        var edits = state.BuildUpdateEdits();
        Assert.Equal(2, edits.Count);
        Assert.Equal("bind-2", edits[0].Id);
        Assert.Equal(Path.GetFullPath(dirC), edits[0].FolderPath);
        Assert.Equal("bind-1", edits[1].Id);
        Assert.Equal(Path.GetFullPath(dirA), edits[1].FolderPath);

        Assert.True(state.TryUnbindFolder(0));
        Assert.True(state.TryUnbindFolder(0));
        Assert.Empty(state.Folders);
        Assert.True(state.Validate(out _));
        Assert.Empty(state.BuildUpdateEdits());
    }

    [Fact]
    public void Sidebar_files_root_state_switches_roots_and_resets_navigation_safely()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "repo-a", "src");
        var dirB = Path.Combine(Path.GetTempPath(), "repo-b", "src");
        var dirC = Path.Combine(Path.GetTempPath(), "repo-c", "docs");
        var project = new InspirationProject("proj-1", "Gateway", dirA, DateTime.UtcNow, 0)
        {
            Folders =
            [
                new InspirationProjectFolder("bind-1", dirA),
                new InspirationProjectFolder("bind-2", dirB)
            ]
        };

        var rootState = new SidebarFilesRootState();
        var initial = rootState.ApplyProject(project);
        Assert.True(initial.RootChanged);
        Assert.True(initial.ShouldResetNavigation);
        Assert.Equal(2, rootState.Roots.Count);
        Assert.Contains("repo-a", rootState.Roots[0].DisplayName);
        Assert.Contains("主", rootState.Roots[0].DisplayName);
        Assert.Contains("repo-b", rootState.Roots[1].DisplayName);
        Assert.Equal(dirA, rootState.SelectedRoot!.FolderPath);

        var switched = rootState.SelectRoot(dirB);
        Assert.True(switched.RootChanged);
        Assert.True(switched.ShouldResetNavigation);
        Assert.Equal(dirB, rootState.SelectedRoot!.FolderPath);

        // Same project update that keeps selected root path intact does not reset navigation.
        var reordered = project with
        {
            Folders =
            [
                new InspirationProjectFolder("bind-1", dirA),
                new InspirationProjectFolder("bind-2", dirB),
                new InspirationProjectFolder("bind-3", dirC)
            ]
        };
        var unchanged = rootState.ApplyProject(reordered);
        Assert.False(unchanged.RootChanged);
        Assert.False(unchanged.ShouldResetNavigation);
        Assert.Equal(dirB, rootState.SelectedRoot!.FolderPath);

        // Replacing the currently selected binding in-place resets navigation to the new folder.
        var replaced = project with
        {
            Folders =
            [
                new InspirationProjectFolder("bind-1", dirA),
                new InspirationProjectFolder("bind-2", dirC)
            ]
        };
        var afterReplace = rootState.ApplyProject(replaced);
        Assert.True(afterReplace.RootChanged);
        Assert.True(afterReplace.ShouldResetNavigation);
        Assert.Equal(dirC, rootState.SelectedRoot!.FolderPath);

        // Unbinding all folders resets cleanly.
        var zeroFolders = project with { FolderPath = string.Empty, Folders = [] };
        var cleared = rootState.ApplyProject(zeroFolders);
        Assert.True(cleared.ShouldResetNavigation);
        Assert.Null(rootState.SelectedRoot);
    }

    [Fact]
    public void Main_projects_page_and_sidebar_files_xaml_expose_expected_controls()
    {
        var repoRoot = FindRepositoryRoot();
        var projectsXaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "ProjectMemoryPage.xaml"));
        var filesXaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarFilesPage.xaml"));

        var projectAutomationIds = projectsXaml.Descendants()
            .Select(el => (string?)el.Attribute("AutomationProperties.AutomationId"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("MemoryCreateProjectButton", projectAutomationIds);
        Assert.Contains("ProjectSummaryCard", projectAutomationIds);
        Assert.Contains("ProjectEditButton", projectAutomationIds);
        Assert.Contains("ProjectArchiveButton", projectAutomationIds);

        var filesAutomationIds = filesXaml.Descendants()
            .Select(el => (string?)el.Attribute("AutomationProperties.AutomationId"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("SidebarFilesRootCombo", filesAutomationIds);
    }

    [Fact]
    public void Projects_scroll_header_actions_and_memory_body_together_with_a_bounded_selector()
    {
        var page = XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "ProjectMemoryPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => page.Descendants().Single(element => (string?)element.Attribute(x + "Name") == name);

        var scroll = Assert.Single(page.Descendants(), element => element.Name.LocalName == "ScrollViewer");
        Assert.Equal("ProjectPageScrollViewer", (string?)scroll.Attribute("AutomationProperties.AutomationId"));
        foreach (var name in new[] { "HeaderGrid", "ProjectSummaryCard", "FilterGrid", "MemoryContentText", "MemoryFooterText" })
            Assert.Contains(scroll, Named(name).Ancestors());
        Assert.Equal("340", (string?)Named("MemoriesList").Attribute("MaxHeight"));
        Assert.Equal("True", (string?)Named("MemoriesList").Attribute("ScrollViewer.IsVerticalScrollChainingEnabled"));
        Assert.Same(Named("ProjectSummaryGrid"), Named("ProjectSummaryActions").Parent);
        Assert.Equal("NoWrap", (string?)Named("ProjectSummaryNameText").Attribute("TextWrapping"));
    }

    [Fact]
    public void Project_memory_toast_floats_above_scroll_and_uses_the_window_glass_host()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var page = XDocument.Load(Path.Combine(app, "ProjectMemoryPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace local = "using:LLMGateway.App";
        XElement Named(string name) => page.Descendants().Single(element => (string?)element.Attribute(x + "Name") == name);
        var toast = Named("ProjectMemoryStatusToastSurface");
        var status = Named("StatusBar");
        Assert.Same(Named("ContentScrollViewer").Parent, toast.Parent);
        Assert.Same(toast, status.Parent);
        Assert.Equal("Right", (string?)toast.Attribute("HorizontalAlignment"));
        Assert.Equal("Bottom", (string?)toast.Attribute("VerticalAlignment"));
        Assert.Equal("Collapsed", (string?)toast.Attribute("Visibility"));
        Assert.Equal("True", (string?)toast.Attribute(local + "ContentCard.IsSurface"));
        Assert.Equal("True", (string?)toast.Attribute(local + "ContentCard.IsFloatingSurface"));
        Assert.Equal("True", (string?)status.Attribute("IsClosable"));
        Assert.Equal("Polite", (string?)status.Attribute("AutomationProperties.LiveSetting"));
        var severityBrushes = status.Descendants().Where(el =>
            ((string?)el.Attribute(x + "Key"))?.StartsWith("InfoBar", StringComparison.Ordinal) == true).ToArray();
        Assert.Equal(4, severityBrushes.Length);
        Assert.All(severityBrushes, brush => Assert.Equal("Transparent", (string?)brush.Attribute("Color")));
        var shell = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("ContentCard.GetIsFloatingSurface(card)", shell, StringComparison.Ordinal);
        Assert.Contains("LiquidGlassSurface.SetLensSource(card, _lensSource)", shell, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }
        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
