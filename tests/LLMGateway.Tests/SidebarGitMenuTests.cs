using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarGitMenuTests
{
    [Fact]
    public void Git_menu_and_inspector_overlay_the_unframed_canvas_with_flush_bottom_edge()
    {
        var appDirectory = FindAppDirectory();
        var xaml = XDocument.Load(Path.Combine(appDirectory, "SidebarGitPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = xaml.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "GitPageRoot");
        var overlay = root.Parent!;
        var menu = overlay.Elements().Single(element => (string?)element.Attribute(x + "Name") == "GitMenuPanel");
        var canvas = root.Elements().Single(element => (string?)element.Attribute(x + "Name") == "DandelionSurface");
        var inspector = overlay.Elements().Single(element => (string?)element.Attribute(x + "Name") == "InspectorCard");

        Assert.Equal("GitOverlayHost_SizeChanged", (string?)overlay.Attribute("SizeChanged"));
        Assert.Null(root.Attribute("RowDefinitions"));
        Assert.Equal("Grid", canvas.Name.LocalName);
        Assert.Null(canvas.Attribute("Background"));
        Assert.Null(menu.Attribute("Width"));
        Assert.Equal("Stretch", (string?)menu.Attribute("HorizontalAlignment"));
        Assert.Equal("Bottom", (string?)inspector.Attribute("VerticalAlignment"));
        Assert.Equal("Stretch", (string?)inspector.Attribute("HorizontalAlignment"));
        Assert.Equal("6,0,6,0", (string?)inspector.Attribute("Margin"));
        Assert.Equal("8,8,0,0", (string?)inspector.Attribute("CornerRadius"));
        Assert.Equal("1,1,1,0", (string?)inspector.Attribute("BorderThickness"));
        Assert.Contains(menu.Descendants(), element => (string?)element.Attribute(x + "Name") == "GitMenuSlide");
        Assert.Contains(inspector.Descendants(), element => (string?)element.Attribute(x + "Name") == "InspectorSlide");
        Assert.DoesNotContain(root.Descendants(), element => (string?)element.Attribute(x + "Name") == "InspectorCard");
        Assert.DoesNotContain(root.Descendants(), element => (string?)element.Attribute(x + "Name") == "HeaderCard");
        foreach (var name in new[] { "RepoTitleText", "RepoSummaryText", "RootSelectorCombo", "RefreshButton", "ShowPrunableToggle" })
        {
            var control = Assert.Single(overlay.Descendants(), element => (string?)element.Attribute(x + "Name") == name);
            Assert.Contains(menu, control.Ancestors());
        }
        Assert.Contains(menu.Descendants(), element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "SidebarGitSwitchProjectButton");
        Assert.Equal("Grid", menu.Elements().Single(element => element.Name.LocalName != "Border.RenderTransform").Name.LocalName);
        Assert.Equal("GitMenuPanel_PointerEntered", (string?)menu.Attribute("PointerEntered"));
        Assert.Equal("GitMenuPanel_PointerMoved", (string?)menu.Attribute("PointerMoved"));
        Assert.Equal("GitMenuPanel_PointerExited", (string?)menu.Attribute("PointerExited"));
        Assert.Equal("GitMenuPanel_PointerExited", (string?)menu.Attribute("PointerCanceled"));
        var rootCombo = menu.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "RootSelectorCombo");
        Assert.Equal("RootSelectorCombo_DropDownOpened", (string?)rootCombo.Attribute("DropDownOpened"));
        Assert.Equal("RootSelectorCombo_DropDownClosed", (string?)rootCombo.Attribute("DropDownClosed"));
    }

    [Fact]
    public void Git_menu_joins_header_surface_and_tracks_hover_and_element_selection()
    {
        var appDirectory = FindAppDirectory();
        var windowCode = File.ReadAllText(Path.Combine(appDirectory, "InspirationWindow.xaml.cs"));
        var gitCode = File.ReadAllText(Path.Combine(appDirectory, "SidebarGitPage.xaml.cs"));

        Assert.Contains("GitPageContent.ConfigureMenuTrigger(PageNavigationButton,", windowCode);
        Assert.Contains("GitPageContent.MenuSurfaceVisibilityChanged += UpdateHeaderCorners;", windowCode);
        Assert.Contains("GitPageContent.MenuSurfaceVisibilityChanged -= UpdateHeaderCorners;", windowCode);
        Assert.Contains("GitPageContent.IsMenuSurfaceVisible ? GitPageContent.MenuSurface", windowCode);
        Assert.Contains("GitPageContent.SetElementSelectionActive(isActive);", windowCode);
        Assert.Contains("SidebarFilesToolbarState", gitCode);
        Assert.Contains("SidebarBrowserHoverTracker", gitCode);
        Assert.Contains("SyncMenuPointerExit()", gitCode);
        Assert.Contains("StartMenuExit()", gitCode);
        Assert.Contains("SidebarBottomSlide.Resolve", gitCode);
        Assert.Contains("ApplyMaterialSurfaces(_appearanceState);", gitCode);
        Assert.Contains("ApplyInspectorMaterial(state);", gitCode);
    }

    [Fact]
    public void Bottom_slide_enters_from_below_and_reverses_from_live_offset()
    {
        var open = SidebarBottomSlide.Resolve(panelHeight: 160, hostHeight: 500, currentY: 0, opening: true, fromClosed: true);
        Assert.Equal(160, open.From);
        Assert.Equal(0, open.To);

        var closeMid = SidebarBottomSlide.Resolve(panelHeight: 160, hostHeight: 500, currentY: 42, opening: false);
        Assert.Equal(42, closeMid.From);
        Assert.Equal(160, closeMid.To);

        var reopenMid = SidebarBottomSlide.Resolve(panelHeight: 160, hostHeight: 500, currentY: 110, opening: true, fromClosed: false);
        Assert.Equal(110, reopenMid.From);
        Assert.Equal(0, reopenMid.To);

        Assert.True(SidebarBottomSlide.EntranceDuration > SidebarTopSlide.EntranceDuration);
        Assert.True(SidebarBottomSlide.ExitDuration > SidebarTopSlide.ExitDuration);
    }

    [Fact]
    public void WebDav_sync_panel_matches_settings_card_corner_radius_and_surface_opt_in()
    {
        var appDirectory = FindAppDirectory();
        var xaml = XDocument.Load(Path.Combine(appDirectory, "Controls", "WebDavSyncPanel.xaml"));
        XNamespace local = "using:LLMGateway.App";
        var border = xaml.Root!.Elements().Single(element => element.Name.LocalName == "Border");

        Assert.Equal("10", (string?)border.Attribute("CornerRadius"));
        Assert.Equal("True", (string?)border.Attribute(local + "ContentCard.IsSurface"));
        Assert.Equal("{ThemeResource CardBackgroundFillColorDefaultBrush}", (string?)border.Attribute("Background"));
    }

    private static string FindAppDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var appDirectory = Path.Combine(directory.FullName, "src", "LLMGateway.App");
            if (Directory.Exists(appDirectory)) return appDirectory;
        }

        throw new DirectoryNotFoundException("Could not locate the LLMGateway.App source directory.");
    }
}
