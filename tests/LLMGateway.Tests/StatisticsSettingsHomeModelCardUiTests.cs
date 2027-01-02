using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class StatisticsSettingsHomeModelCardUiTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData("overview", "overview")]
    [InlineData("race", "race")]
    [InlineData("search", "search")]
    [InlineData("logs", "logs")]
    [InlineData("unknown", "overview")]
    [InlineData(null, "overview")]
    public void Statistics_scroll_offsets_are_scoped_to_known_tabs(string? tab, string expected)
        => Assert.Equal(expected, StatisticsHeaderScrollRules.NormalizeTabKey(tab));

    [Fact]
    public void Settings_category_rules_normalize_and_gate_appearance_preview()
    {
        Assert.Equal(
            ["appearance", "window", "memory-sync", "sidebar", "diagnostics"],
            SettingsCategoryRules.Categories.Select(static c => c.Key).ToArray());
        Assert.Equal("appearance", SettingsCategoryRules.NormalizeCategory(null));
        Assert.Equal("appearance", SettingsCategoryRules.NormalizeCategory("unknown"));
        Assert.Equal("window", SettingsCategoryRules.NormalizeCategory("window"));

        Assert.True(SettingsCategoryRules.IsAppearancePreviewVisible(true, "settings", "appearance"));
        Assert.False(SettingsCategoryRules.IsAppearancePreviewVisible(false, "settings", "appearance"));
        Assert.False(SettingsCategoryRules.IsAppearancePreviewVisible(true, "home", "appearance"));
        Assert.False(SettingsCategoryRules.IsAppearancePreviewVisible(true, "settings", "diagnostics"));
    }

    [Fact]
    public void Home_floating_bar_clearance_and_narrow_thresholds_prevent_overlap()
    {
        Assert.Equal(116, HomeFloatingBarLayoutRules.ComputeBottomClearance(48, 72, 20));
        Assert.Equal(140, HomeFloatingBarLayoutRules.ComputeBottomClearance(140, 72, 20));
        Assert.True(HomeFloatingBarLayoutRules.ShouldUseCompactFloatingBar(420));
        Assert.False(HomeFloatingBarLayoutRules.ShouldUseCompactFloatingBar(520));
        Assert.True(HomeFloatingBarLayoutRules.ShouldStackFloatingBarGroups(360));
        Assert.False(HomeFloatingBarLayoutRules.ShouldStackFloatingBarGroups(420));
    }

    [Fact]
    public void Model_card_interaction_rules_block_interactive_controls_selection_toggle_and_drag()
    {
        Assert.False(ModelCardInteractionRules.ShouldBlockCardActivation(
            ["TextBlock", "StackPanel"],
            hasActiveTextSelection: false,
            isToggleContainerHit: false,
            isDragInProgress: false,
            nowTickMs: 2000,
            lastDragEndTickMs: 1000));

        Assert.True(ModelCardInteractionRules.ShouldBlockCardActivation(
            ["Button", "StackPanel"],
            hasActiveTextSelection: false,
            isToggleContainerHit: false,
            isDragInProgress: false,
            nowTickMs: 2000,
            lastDragEndTickMs: 0));

        Assert.True(ModelCardInteractionRules.ShouldBlockCardActivation(
            ["TextBlock"],
            hasActiveTextSelection: true,
            isToggleContainerHit: false,
            isDragInProgress: false,
            nowTickMs: 2000,
            lastDragEndTickMs: 0));

        Assert.True(ModelCardInteractionRules.ShouldBlockCardActivation(
            ["Border"],
            hasActiveTextSelection: false,
            isToggleContainerHit: true,
            isDragInProgress: false,
            nowTickMs: 2000,
            lastDragEndTickMs: 0));

        Assert.True(ModelCardInteractionRules.ShouldBlockCardActivation(
            ["Border"],
            hasActiveTextSelection: false,
            isToggleContainerHit: false,
            isDragInProgress: true,
            nowTickMs: 2000,
            lastDragEndTickMs: 0));

        Assert.True(ModelCardInteractionRules.ShouldBlockCardActivation(
            ["Border"],
            hasActiveTextSelection: false,
            isToggleContainerHit: false,
            isDragInProgress: false,
            nowTickMs: 1200,
            lastDragEndTickMs: 1000));

        Assert.True(ModelCardInteractionRules.ShouldStackCardActionRow(220));
        Assert.False(ModelCardInteractionRules.ShouldStackCardActionRow(300));
        Assert.True(ModelCardInteractionRules.ShouldStackCardActionRow(280, hasFastMode: true));
        Assert.False(ModelCardInteractionRules.ShouldStackCardActionRow(300, hasFastMode: true));
        Assert.Equal("编辑模型 qwen4-35b-a3b-nvfp4，未运行 · 已启用",
            ModelCardInteractionRules.BuildCardAccessibleName("qwen4-35b-a3b-nvfp4", "未运行 · 已启用"));
    }

    [Fact]
    public void Statistics_title_tabs_and_content_share_one_bounded_virtualizing_viewport()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        var ui = doc.Root!.Name.Namespace;
        var stats = Assert.Single(doc.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "StatisticsSection");
        // The initial wide layout adopts Skills' leading inset, without moving the trailing rail.
        Assert.Equal("28,0,28,0", (string?)stats.Attribute("Margin"));
        Assert.Null(stats.Attribute("MaxWidth"));
        Assert.Equal("StatisticsSection_SizeChanged", (string?)stats.Attribute("SizeChanged"));
        var list = Assert.Single(stats.Elements(ui + "ListView"));
        Assert.Equal("LogList", (string?)list.Attribute(Xaml + "Name"));
        Assert.Equal("LogList_Loaded", (string?)list.Attribute("Loaded"));
        Assert.Empty(list.Elements(ui + "ListView.ItemsPanel")); // Keep native ItemsStackPanel virtualization.
        Assert.Empty(stats.Descendants(ui + "ScrollViewer"));
        Assert.Equal("0,0,-20,0", (string?)list.Attribute("Margin"));
        Assert.Equal("0,28,20,48", (string?)list.Attribute("Padding"));

        var header = Assert.Single(list.Elements(ui + "ListView.Header"));
        var content = Assert.Single(header.Elements(ui + "StackPanel"));
        Assert.Equal(["StatisticsTitleHost", "StatisticsTabs", "UsageFrame", "LogsSection"],
            content.Elements().Select(x => (string?)x.Attribute(Xaml + "Name")));
        Assert.All(content.Elements().Prepend(content),
            node => Assert.Equal("0", ((string?)node.Attribute("Margin") ?? "0").Split(',')[0].Trim()));
        Assert.Equal("Stretch", (string?)content.Attribute("HorizontalAlignment"));

        var mainCode = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        var scrollCode = File.ReadAllText(Path.Combine(app, "MainPage.StatisticsScroll.cs"));
        Assert.DoesNotContain("LogList.ScrollIntoView", mainCode, StringComparison.Ordinal);
        Assert.DoesNotContain("StatisticsTitleHost.Visibility", scrollCode, StringComparison.Ordinal);
        Assert.Contains("WidePageMarginThreshold = 900;", mainCode, StringComparison.Ordinal);
        Assert.Matches(@"MainContentMargin\(bool wide\)\s*=>\s*wide\s*\?\s*new Thickness\(28, 28, 28, 48\)\s*:\s*new Thickness\(16, 20, 16, 32\);", mainCode);
        Assert.Contains("var margin = MainContentMargin(ActualWidth >= WidePageMarginThreshold);", scrollCode, StringComparison.Ordinal);
        Assert.Contains("var gutter = Math.Min(margin.Right, 20);", scrollCode, StringComparison.Ordinal);
        Assert.Contains("new Thickness(margin.Left, 0, margin.Right, 0)", scrollCode, StringComparison.Ordinal);
        Assert.Contains("new Thickness(0, 0, -gutter, 0)", scrollCode, StringComparison.Ordinal);
        Assert.Contains("new Thickness(0, margin.Top, gutter, margin.Bottom)", scrollCode, StringComparison.Ordinal);
        Assert.Contains("DetachStatisticsScrollViewers();", mainCode, StringComparison.Ordinal);
        Assert.Contains("SaveCurrentStatisticsTabScrollOffset(_statisticsSubview);", mainCode, StringComparison.Ordinal);
        Assert.Contains("-= ActiveStatisticsScrollViewer_ViewChanged;", scrollCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_xaml_groups_existing_cards_under_five_localized_tabs_without_duplicates()
    {
        var root = FindRepositoryRoot();
        var doc = XDocument.Load(Path.Combine(root, "src", "LLMGateway.App", "MainPage.xaml"));
        var ui = doc.Root!.Name.Namespace;
        var settings = Assert.Single(doc.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "SettingsSection");
        var selectorBar = Assert.Single(settings.Descendants(ui + "SelectorBar"));
        Assert.Equal("SettingsCategorySelectorBar", (string?)selectorBar.Attribute("AutomationProperties.AutomationId"));
        var items = selectorBar.Elements(ui + "SelectorBarItem").ToArray();
        Assert.Equal(["appearance", "window", "memory-sync", "sidebar", "diagnostics"], items.Select(x => (string?)x.Attribute("Tag")));
        Assert.Equal(new[] { "Appearance", "Window", "MemorySync", "Sidebar", "Diagnostics" }
                .Select(property => $"{{x:Bind LanguagePreference.Text.{property}, Mode=OneWay}}"),
            items.Select(x => (string?)x.Attribute("Text")));

        var appearanceGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsAppearancePanel");
        var windowGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsWindowPanel");
        var memorySyncGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsMemorySyncPanel");
        var diagnosticsGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsDiagnosticsPanel");
        var routingGroup = Assert.Single(doc.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "ModelSelectorSection");

        Assert.Single(appearanceGroup.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "AppearanceSettingsCard");
        Assert.Single(appearanceGroup.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "ModelNameBeautificationCard");
        Assert.Single(appearanceGroup.Descendants(ui + "ToggleSwitch"), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "ModelNameBeautificationSwitch");
        Assert.Single(appearanceGroup.Descendants(ui + "ComboBox"),
            x => (string?)x.Attribute("AutomationProperties.AutomationId") == "InterfaceLanguageSelector");
        Assert.Single(windowGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "CloseToTraySwitch");
        Assert.Single(windowGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "SidebarOpenAiQuotaVisibilitySwitch");
        Assert.DoesNotContain(memorySyncGroup.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "ProjectMemorySettingsCard");
        Assert.Single(routingGroup.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "ProjectMemorySettingsCard");
        Assert.Single(memorySyncGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "WebDavSyncSettingsPanel");
        Assert.Single(diagnosticsGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "DiagnosticsSettingsPanel");
        Assert.Single(diagnosticsGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "DetailedLoggingSwitch");
        Assert.Single(diagnosticsGroup.Descendants(), x => x.Name.LocalName == "ElementMarkerSettingsControl");
    }

    [Fact]
    public void WebDav_sync_status_uses_bottom_right_material_toast_and_model_card_uses_raw_display_name()
    {
        var root = FindRepositoryRoot();
        var appDir = Path.Combine(root, "src", "LLMGateway.App");
        var webDavXaml = XDocument.Load(Path.Combine(appDir, "Controls", "WebDavSyncPanel.xaml"));
        Assert.DoesNotContain(webDavXaml.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "SyncInfoBar");

        var mainDoc = XDocument.Load(Path.Combine(appDir, "MainPage.xaml"));
        var ui = mainDoc.Root!.Name.Namespace;
        var rootHost = Assert.Single(mainDoc.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "RootContentHost");
        var surface = Assert.Single(mainDoc.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "WebDavSyncStatusToastSurface");
        Assert.Same(rootHost, surface.Parent);
        Assert.Equal("Right", (string?)surface.Attribute("HorizontalAlignment"));
        Assert.Equal("Bottom", (string?)surface.Attribute("VerticalAlignment"));
        Assert.Equal("Collapsed", (string?)surface.Attribute("Visibility"));
        var infoBar = Assert.Single(surface.Elements(ui + "InfoBar"));
        Assert.Equal("WebDavSyncStatusInfoBar", (string?)infoBar.Attribute(Xaml + "Name"));
        Assert.Equal("Transparent", (string?)infoBar.Attribute("Background"));
        var resources = infoBar.Element(ui + "InfoBar.Resources")!.Elements(ui + "SolidColorBrush").ToArray();
        Assert.Equal(
            [
                "InfoBarInformationalSeverityBackgroundBrush",
                "InfoBarSuccessSeverityBackgroundBrush",
                "InfoBarWarningSeverityBackgroundBrush",
                "InfoBarErrorSeverityBackgroundBrush"
            ],
            resources.Select(static r => (string?)r.Attribute(Xaml + "Key")));
        Assert.All(resources, static r => Assert.Equal("Transparent", (string?)r.Attribute("Color")));

        var mainCode = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml.cs"));
        Assert.Contains("MaterialSurface.Apply(WebDavSyncStatusToastSurface, state, floating: true);", mainCode, StringComparison.Ordinal);
        Assert.Contains("LiquidGlassSurface.SetLensSource(WebDavSyncStatusToastSurface, _lensSource);", mainCode, StringComparison.Ordinal);
        Assert.Contains("public string DisplayName => _source.DisplayName;", mainCode, StringComparison.Ordinal);
        Assert.DoesNotContain("public string DisplayName => ModelNameFormatter.Format(_source.DisplayName)", mainCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Basalt_no_longer_shows_redundant_hints_and_uses_documented_autosave()
    {
        var root = FindRepositoryRoot();
        var basaltCode = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "MainPage.Basalt.cs"));
        var basaltDoc = File.ReadAllText(Path.Combine(root, "docs", "basalt-managed-provider.md"));
        Assert.DoesNotContain("点击编辑按钮", basaltCode + basaltDoc, StringComparison.Ordinal);
        Assert.DoesNotContain("卡片上的「编辑」", basaltCode + basaltDoc, StringComparison.Ordinal);
        Assert.DoesNotContain("当前部署来源：", basaltCode, StringComparison.Ordinal);
        Assert.Contains("点右侧模型卡片", basaltDoc, StringComparison.Ordinal);
        Assert.Contains("部署", basaltCode, StringComparison.Ordinal);
        Assert.Contains("随有效修改自动保存，不会重启", basaltDoc, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
