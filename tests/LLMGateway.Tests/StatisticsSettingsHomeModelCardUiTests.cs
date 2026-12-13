using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class StatisticsSettingsHomeModelCardUiTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Statistics_header_collapses_only_with_headroom_and_restores_reliably_at_top()
    {
        Assert.False(StatisticsHeaderScrollRules.ComputeNextCollapsed(false, 0, 200, 48));
        Assert.False(StatisticsHeaderScrollRules.ComputeNextCollapsed(false, 12, 200, 48));
        // Insufficient scrollable headroom must not collapse and trigger bounce loop.
        Assert.False(StatisticsHeaderScrollRules.ComputeNextCollapsed(false, 24, 52, 48));
        Assert.True(StatisticsHeaderScrollRules.ComputeNextCollapsed(false, 24, 120, 48));
        // Hysteresis keeps collapsed header collapsed until near top.
        Assert.True(StatisticsHeaderScrollRules.ComputeNextCollapsed(true, 10, 120, 48));
        Assert.False(StatisticsHeaderScrollRules.ComputeNextCollapsed(true, 1.5, 120, 48));
        Assert.False(StatisticsHeaderScrollRules.ComputeNextCollapsed(true, 30, 0, 48));
    }

    [Fact]
    public void Settings_category_rules_normalize_and_gate_appearance_preview()
    {
        Assert.Equal(
            ["appearance", "window", "memory-sync", "diagnostics"],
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
    public void Statistics_xaml_pins_selector_bar_collapses_title_and_unsubscribes_on_unload()
    {
        var root = FindRepositoryRoot();
        var doc = XDocument.Load(Path.Combine(root, "src", "LLMGateway.App", "MainPage.xaml"));
        var ui = doc.Root!.Name.Namespace;
        var stats = Assert.Single(doc.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "StatisticsSection");
        var titleHost = Assert.Single(stats.Elements(ui + "Border"), x => (string?)x.Attribute(Xaml + "Name") == "StatisticsTitleHost");
        Assert.Equal("0", (string?)titleHost.Attribute("Grid.Row"));
        var tabs = Assert.Single(stats.Elements(ui + "SelectorBar"), x => (string?)x.Attribute(Xaml + "Name") == "StatisticsTabs");
        Assert.Equal("1", (string?)tabs.Attribute("Grid.Row"));
        var scroller = Assert.Single(stats.Elements(ui + "ScrollViewer"), x => (string?)x.Attribute(Xaml + "Name") == "StatisticsUsageScrollViewer");
        Assert.Equal("2", (string?)scroller.Attribute("Grid.Row"));
        Assert.Equal("StatisticsUsageScrollViewer_Loaded", (string?)scroller.Attribute("Loaded"));
        // The native overlay scrollbar occupies the outer gutter, not the statistics frame.
        Assert.Equal("0,0,-20,0", (string?)scroller.Attribute("Margin"));
        var frame = Assert.Single(scroller.Elements(ui + "Frame"), x => (string?)x.Attribute(Xaml + "Name") == "UsageFrame");
        Assert.Equal("0,0,20,0", (string?)frame.Attribute("Margin"));
        Assert.Equal("Disabled", (string?)scroller.Attribute("HorizontalScrollMode"));
        var logs = Assert.Single(stats.Elements(ui + "Grid"), x => (string?)x.Attribute(Xaml + "Name") == "LogsSection");
        Assert.Equal("2", (string?)logs.Attribute("Grid.Row"));
        var logList = Assert.Single(logs.Descendants(ui + "ListView"), x => (string?)x.Attribute(Xaml + "Name") == "LogList");
        Assert.Equal("LogList_Loaded", (string?)logList.Attribute("Loaded"));

        var mainCode = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var scrollCode = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "MainPage.StatisticsScroll.cs"));
        Assert.Contains("DetachStatisticsScrollViewers();", mainCode, StringComparison.Ordinal);
        Assert.Contains("SaveCurrentStatisticsTabScrollOffset(_statisticsSubview);", mainCode, StringComparison.Ordinal);
        Assert.Contains("-= ActiveStatisticsScrollViewer_ViewChanged;", scrollCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_xaml_groups_existing_cards_under_four_selector_bar_tabs_without_duplicates()
    {
        var root = FindRepositoryRoot();
        var doc = XDocument.Load(Path.Combine(root, "src", "LLMGateway.App", "MainPage.xaml"));
        var ui = doc.Root!.Name.Namespace;
        var settings = Assert.Single(doc.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "SettingsSection");
        var selectorBar = Assert.Single(settings.Descendants(ui + "SelectorBar"));
        Assert.Equal("SettingsCategorySelectorBar", (string?)selectorBar.Attribute("AutomationProperties.AutomationId"));
        var items = selectorBar.Elements(ui + "SelectorBarItem").ToArray();
        Assert.Equal(["appearance", "window", "memory-sync", "diagnostics"], items.Select(x => (string?)x.Attribute("Tag")));
        Assert.Equal(["外观", "窗口与启动", "记忆与同步", "诊断"], items.Select(x => (string?)x.Attribute("Text")));

        var appearanceGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsAppearancePanel");
        var windowGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsWindowPanel");
        var memorySyncGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsMemorySyncPanel");
        var diagnosticsGroup = Assert.Single(settings.Elements(ui + "StackPanel"), x => (string?)x.Attribute(Xaml + "Name") == "SettingsDiagnosticsPanel");

        Assert.Single(appearanceGroup.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "AppearanceSettingsCard");
        Assert.Single(windowGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "CloseToTraySwitch");
        Assert.Single(windowGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "SidebarOpenAiQuotaVisibilitySwitch");
        Assert.Single(memorySyncGroup.Descendants(), x => (string?)x.Attribute("AutomationProperties.AutomationId") == "ProjectMemorySettingsCard");
        Assert.Single(memorySyncGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "WebDavSyncSettingsPanel");
        Assert.Single(diagnosticsGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "DiagnosticsSettingsPanel");
        Assert.Single(diagnosticsGroup.Descendants(), x => (string?)x.Attribute(Xaml + "Name") == "DetailedLoggingSwitch");
        Assert.Single(diagnosticsGroup.Descendants(), x => x.Name.LocalName == "ElementMarkerSettingsControl");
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
