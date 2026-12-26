using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class SidebarGitMenuTests
{
    [Fact]
    public void Git_menu_stretches_over_the_unframed_canvas_and_inspector_has_its_own_slide()
    {
        var appDirectory = FindAppDirectory();
        var xaml = XDocument.Load(Path.Combine(appDirectory, "SidebarGitPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = xaml.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "GitPageRoot");
        var overlay = root.Parent!;
        var menu = overlay.Elements().Single(element => (string?)element.Attribute(x + "Name") == "GitMenuPanel");
        var canvas = root.Elements().Single(element => (string?)element.Attribute(x + "Name") == "DandelionSurface");
        var inspector = root.Elements().Single(element => (string?)element.Attribute(x + "Name") == "InspectorCard");

        Assert.Equal("*,Auto", (string?)root.Attribute("RowDefinitions"));
        Assert.Equal("0", (string?)canvas.Attribute("Grid.Row"));
        Assert.Equal("Grid", canvas.Name.LocalName);
        Assert.Null(canvas.Attribute("Background"));
        Assert.Null(menu.Attribute("Width"));
        Assert.Equal("Stretch", (string?)menu.Attribute("HorizontalAlignment"));
        Assert.Contains(menu.Descendants(), element => (string?)element.Attribute(x + "Name") == "GitMenuSlide");
        Assert.Contains(inspector.Descendants(), element => (string?)element.Attribute(x + "Name") == "InspectorSlide");
        Assert.DoesNotContain(root.Descendants(), element => (string?)element.Attribute(x + "Name") == "HeaderCard");
        foreach (var name in new[] { "RepoTitleText", "RepoSummaryText", "RootSelectorCombo", "RefreshButton", "ShowPrunableToggle" })
        {
            var control = Assert.Single(overlay.Descendants(), element => (string?)element.Attribute(x + "Name") == name);
            Assert.Contains(menu, control.Ancestors());
        }
        Assert.Contains(menu.Descendants(), element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "SidebarGitSwitchProjectButton");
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
