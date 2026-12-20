using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class MainPageHeaderAndCardLayoutTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Fact]
    public void All_main_navigation_titles_and_standalone_details_use_the_home_title_style()
    {
        var source = AppDirectory();
        var app = XDocument.Load(Path.Combine(source, "App.xaml"));
        var style = Assert.Single(app.Descendants(Ui + "Style"),
            node => (string?)node.Attribute(Xaml + "Key") == "GatewayPageTitleStyle");
        Assert.Equal("{StaticResource TitleTextBlockStyle}", (string?)style.Attribute("BasedOn"));

        var main = XDocument.Load(Path.Combine(source, "MainPage.xaml"));
        var mainTitles = new[] { "HomeHeaderTitle", "RoutesPageTitle", "ConnectionsPageTitle", "ProvidersPageTitle",
            "ProviderDetailPageTitle", "SearchPageTitle", "KeysPageTitle", "StatisticsTitleText", "SettingsPageTitle", "AboutPageTitle" };
        foreach (var title in mainTitles) CheckTitle(main, title);

        var skills = XDocument.Load(Path.Combine(source, "SkillsPage.xaml"));
        CheckTitle(skills, "SkillsPageTitle");
        CheckTitle(skills, "SkillTitleText");
        var projects = XDocument.Load(Path.Combine(source, "ProjectMemoryPage.xaml"));
        CheckTitle(projects, "ProjectPageTitle");

        // Two primary destinations are framed XAML pages; the others live in MainPage.
        Assert.Equal(11, main.Descendants(Ui + "NavigationViewItem")
            .Count(item => ((string?)item.Attribute(Xaml + "Name"))?.StartsWith("NavItem", StringComparison.Ordinal) == true));
        var actualMainTitles = main.Descendants(Ui + "TextBlock")
            .Count(node => (string?)node.Attribute("Style") == "{StaticResource GatewayPageTitleStyle}");
        Assert.Equal(mainTitles.Length, actualMainTitles);
    }

    [Fact]
    public void Page_insets_keep_native_viewports_and_remove_stacked_leading_card_gaps()
    {
        var source = AppDirectory();
        var main = XDocument.Load(Path.Combine(source, "MainPage.xaml"));
        XElement Named(string name) => Assert.Single(main.Descendants(), node => (string?)node.Attribute(Xaml + "Name") == name);

        Assert.Equal("28,28,36,120", (string?)Named("HomeContentStackPanel").Attribute("Margin"));
        Assert.Equal("28,28,36,48", (string?)Named("MainContentStackPanel").Attribute("Margin"));
        Assert.Equal("28,28,36,12", (string?)Named("ProviderDetailContent").Attribute("Margin"));
        Assert.Equal("28,0,36,0", (string?)Named("StatisticsSection").Attribute("Margin"));
        Assert.Equal("0,28,20,48", (string?)Named("LogList").Attribute("Padding"));
        Assert.Equal("28,28,28,20", (string?)Named("SkillsSection").Attribute("Padding"));
        Assert.Equal("28,28,28,0", (string?)Named("ProjectMemorySection").Attribute("Padding"));
        Assert.Equal("0,0,12,12", (string?)XDocument.Load(Path.Combine(source, "ProjectMemoryPage.xaml"))
            .Descendants(Ui + "Grid").Single(node => (string?)node.Attribute(Xaml + "Name") == "PageRoot").Attribute("Margin"));

        var code = File.ReadAllText(Path.Combine(source, "MainPage.xaml.cs"));
        Assert.Contains("new Thickness(28, 28, 36, 48)", code);
        Assert.Contains("new Thickness(16, 20, 16, 32)", code);
        Assert.Contains("var leading = ResolveMainContentLeadingInset(host.ActualWidth, margin);", code);
        Assert.Contains("var leading = ResolveMainContentLeadingInset(list.ActualWidth, contentMargin);", code);
    }

    [Fact]
    public void First_level_card_lists_keep_spacing_outside_the_item_and_fill_its_surface()
    {
        var main = XDocument.Load(Path.Combine(AppDirectory(), "MainPage.xaml"));
        var cardStyle = Assert.Single(main.Descendants(Ui + "Style"),
            node => (string?)node.Attribute(Xaml + "Key") == "PageCardListItemStyle");
        var shortStyle = Assert.Single(main.Descendants(Ui + "Style"),
            node => (string?)node.Attribute(Xaml + "Key") == "PageShortGapCardListItemStyle");
        string? Setter(XElement node, string key) => (string?)Assert.Single(node.Elements(Ui + "Setter"),
            setter => (string?)setter.Attribute("Property") == key).Attribute("Value");

        Assert.Equal("0", Setter(cardStyle, "Padding"));
        Assert.Equal("0,0,12,8", Setter(cardStyle, "Margin"));
        Assert.Equal("Stretch", Setter(cardStyle, "VerticalContentAlignment"));
        Assert.Equal("{StaticResource PageCardListItemStyle}", (string?)shortStyle.Attribute("BasedOn"));
        Assert.Equal("0,0,12,6", Setter(shortStyle, "Margin"));
        foreach (var name in new[] { "ProviderList", "ApiKeyList", "LogList" })
        {
            var list = Assert.Single(main.Descendants(Ui + "ListView"),
                node => (string?)node.Attribute(Xaml + "Name") == name);
            Assert.Equal(name == "LogList" ? "{StaticResource PageShortGapCardListItemStyle}" :
                "{StaticResource PageCardListItemStyle}", (string?)list.Attribute("ItemContainerStyle"));
            var template = Assert.Single(list.Elements(Ui + "ListView.ItemTemplate"));
            var surface = Assert.Single(Assert.Single(template.Elements(Ui + "DataTemplate")).Elements(Ui + "Border"));
            Assert.Null(surface.Attribute("Margin"));
            Assert.NotNull(surface.Attribute("Padding"));
        }
    }

    private static void CheckTitle(XDocument page, string name)
    {
        var node = Assert.Single(page.Descendants(Ui + "TextBlock"), element => (string?)element.Attribute(Xaml + "Name") == name);
        Assert.Equal("{StaticResource GatewayPageTitleStyle}", (string?)node.Attribute("Style"));
        Assert.Null(node.Attribute("FontSize"));
        Assert.Null(node.Attribute("FontWeight"));
        Assert.Null(node.Attribute("LineHeight"));
    }

    private static string AppDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "LLMGateway.App");
            if (Directory.Exists(path)) return path;
        }
        throw new DirectoryNotFoundException("Gateway source root not found.");
    }
}
