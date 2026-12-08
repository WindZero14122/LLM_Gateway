using LLMGateway.App;
using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class MainNavigationStatisticsTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] DefaultTags =
        ["home", "racepools", "connections", "providers", "project-memory", "skills", "search", "keys", "usage", "settings", "about"];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("inspiration|home|providers|racepools|usage|logs|keys|search|connections|skills|project-memory|settings|about")]
    [InlineData("home|providers|racepools|usage|logs|keys|search|connections|skills|project-memory|settings|about")]
    public void Fresh_and_legacy_default_profiles_get_the_new_default(string? saved)
        => Assert.Equal(DefaultTags, MainNavigationOrder.Resolve(saved, DefaultTags));

    [Fact]
    public void Customized_profiles_keep_existing_relative_order_and_append_missing_items()
    {
        var order = MainNavigationOrder.Resolve(
            "logs| usage |about|home|inspiration|gone|usage|keys",
            DefaultTags);

        Assert.Equal(
            ["usage", "about", "home", "keys", "racepools", "connections", "providers", "project-memory", "skills", "search", "settings"],
            order);
        Assert.Equal(order, MainNavigationOrder.Resolve(string.Join("|", order), DefaultTags));
    }

    [Fact]
    public void Nearly_default_custom_order_is_not_migrated_as_if_it_were_untouched()
    {
        string[] custom =
            ["home", "providers", "usage", "racepools", "keys", "search", "connections", "skills", "project-memory", "settings", "about"];
        var historical = string.Join("|", custom.Take(3)) + "|logs|" + string.Join("|", custom.Skip(3));
        Assert.Equal(custom, MainNavigationOrder.Resolve(historical, DefaultTags));
    }

    [Fact]
    public void Main_menu_uses_requested_names_and_keeps_existing_tags_and_automation_ids()
    {
        var markup = ReadMainPageXaml();
        var ui = markup.Root!.Name.Namespace;
        var menu = Assert.Single(markup.Descendants(ui + "NavigationView.MenuItems"));
        var items = menu.Elements(ui + "NavigationViewItem").ToArray();
        Assert.Equal(DefaultTags, items.Select(x => Value(x, "Tag")));
        Assert.Equal(["首页", "路由", "连接", "供应商", "项目", "技能", "搜索", "Key", "统计", "设置", "关于"],
            items.Select(x => Value(x, "Content")));
        Assert.Equal(items.Select(x => (string?)x.Attribute(Xaml + "Name")),
            items.Select(x => Value(x, "AutomationProperties.AutomationId")));
        Assert.All(items, x => Assert.Equal("True", Value(x, "CanDrag")));
    }

    [Fact]
    public void Statistics_has_one_tab_bar_and_embeds_existing_logs_and_diagnostics()
    {
        var markup = ReadMainPageXaml();
        var ui = markup.Root!.Name.Namespace;
        var statistics = Named(markup, "StatisticsSection");
        var tabs = Assert.Single(statistics.Descendants(ui + "SelectorBar"));
        Assert.Equal("UsageViewSelectorBar", Value(tabs, "AutomationProperties.AutomationId"));
        var subtabs = tabs.Elements(ui + "SelectorBarItem").ToArray();
        Assert.Equal(["overview", "race", "search", "logs"], subtabs.Select(x => Value(x, "Tag")));
        Assert.Equal(["总览", "竞争池", "搜索", "请求日志"], subtabs.Select(x => Value(x, "Text")));
        Assert.Equal("UsageRequestLogsTab", Value(subtabs[3], "AutomationProperties.AutomationId"));
        Assert.Equal("StatisticsTabs_Loaded", Value(tabs, "Loaded"));
        var logPanel = Named(markup, "LogsSection");
        Assert.Equal("Collapsed", Value(logPanel, "Visibility"));
        Assert.Null(logPanel.Attribute(Xaml + "Load"));
        Assert.Contains(statistics, logPanel.Ancestors());
        Assert.Contains(Named(markup, "DiagnosticsLookupPanel"), logPanel.Descendants());
        Assert.Equal("{x:Bind Logs}", Value(Named(markup, "LogList"), "ItemsSource"));
        Assert.Contains(logPanel.Descendants(), node =>
            Value(node, "AutomationProperties.AutomationId") == "StatisticsRefreshLogs" &&
            Value(node, "Click") == "RefreshLogsButton_Click");
        Assert.Contains(Named(markup, "UsageFrame"), statistics.Descendants());
    }

    [Fact]
    public void Home_keeps_recent_requests_and_provides_a_deep_link_to_the_new_log_tab()
    {
        var markup = ReadMainPageXaml();
        var home = Named(markup, "HomeSection");
        Assert.Equal("{x:Bind RecentRequests}", Value(Named(markup, "RecentRequestList"), "ItemsSource"));
        Assert.Contains(Named(markup, "RecentRequestList"), home.Descendants());
        Assert.Contains(home.Descendants(), node =>
            Value(node, "AutomationProperties.AutomationId") == "HomeOpenRequestLogs" &&
            Value(node, "Click") == "OpenRequestLogs_Click");
        var mainCode = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        Assert.Contains("if (selectedTag == RequestLogsSubview)", mainCode, StringComparison.Ordinal);
        Assert.Contains("RootNavView.SelectedItem = NavItemUsage;", mainCode, StringComparison.Ordinal);
        Assert.Contains("await LoadDiagnosticsLookupAsync();", mainCode, StringComparison.Ordinal);
        Assert.Contains("_usageLedger.GetRecentAsync(200)", mainCode, StringComparison.Ordinal);
    }

    [Fact]
    public void About_is_standalone_with_version_live_status_actual_data_root_and_links()
    {
        var markup = ReadMainPageXaml();
        var ui = markup.Root!.Name.Namespace;
        var settings = Named(markup, "SettingsSection");
        Assert.DoesNotContain(settings.Descendants(ui + "TextBlock"), x => Value(x, "Text") == "关于");
        Assert.Contains(Named(markup, "DetailedLoggingSwitch"), settings.Descendants());
        Assert.Contains(Named(markup, "DiagnosticsSettingsPanel"), settings.Descendants());

        var about = Named(markup, "AboutSection");
        Assert.Contains(Named(markup, "AboutVersionText"), about.Descendants());
        Assert.Contains(Named(markup, "AboutGatewayStatusText"), about.Descendants());
        Assert.Contains(Named(markup, "AboutApiBaseText"), about.Descendants());
        Assert.Contains(about.Descendants(ui + "TextBlock"), x => Value(x, "Text") == "{x:Bind DataDirectorySummary}");
        Assert.Equal(2, about.Descendants(ui + "Hyperlink").Count());
    }

    private static string? Value(XElement node, string attribute) => (string?)node.Attribute(attribute);

    private static XElement Named(XDocument markup, string name)
        => Assert.Single(markup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == name);

    private static XDocument ReadMainPageXaml()
        => XDocument.Load(Path.Combine(RepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml"));

    private static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
