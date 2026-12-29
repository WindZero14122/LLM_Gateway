using LLMGateway.App;
using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class MainNavigationStatisticsTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] DefaultTags =
        ["home", "racepools", "connections", "providers", "project-memory", "skills", "search", "keys", "usage", "settings", "about"];

    [Fact]
    public void Inline_navigation_keeps_the_native_toggle_and_a_full_width_scroll_extent()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XElement Named(string name) => Assert.Single(doc.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == name);
        var nav = Named("RootNavView");
        Assert.Equal("Left", (string?)nav.Attribute("PaneDisplayMode"));
        Assert.NotEqual("False", (string?)nav.Attribute("IsPaneToggleButtonVisible"));
        foreach (var page in new[] { "Home", "Main" })
        {
            // Direct max-width children can leave the viewport when the navigation pane closes.
            var viewport = Assert.Single(Named(page + "ScrollViewer").Elements());
            Assert.Equal("Grid", viewport.Name.LocalName);
            Assert.Null(viewport.Attribute("MaxWidth"));
            Assert.Same(viewport, Named(page + "ContentStackPanel").Parent);
        }

        var source = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("StabilizeInlineNavigation();", source);
        Assert.Contains("(\"ClosedCompactLeft\", \"OpenInlineLeft\")", source);
        Assert.Contains("(\"OpenInlineLeft\", \"ClosedCompactLeft\")", source);
        Assert.DoesNotContain("states.Transitions.Clear()", source);
    }

    [Fact]
    public void Inline_navigation_replaces_the_content_slide_with_reversible_width_motion()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var motion = source[source.IndexOf("private void StabilizeInlineNavigation()", StringComparison.Ordinal)
            ..source.IndexOf("private void Page_Loaded(", StringComparison.Ordinal)];
        Assert.Contains("RegisterPropertyChangedCallback(SplitView.IsPaneOpenProperty", motion);
        Assert.Contains("root.ColumnDefinitions[0].ActualWidth", motion);
        Assert.Contains("UISettings().AnimationsEnabled", motion);
        Assert.Contains("!animationsEnabled", motion);
        Assert.Contains("_inlineMotion?.Stop()", motion);
        Assert.Contains("nameof(SplitView.OpenPaneLength)", motion);
        Assert.DoesNotContain("nameof(SplitView.CompactPaneLength)", motion);
        Assert.Contains("nameof(ColumnDefinition.MinWidth)", motion);
        Assert.Contains("Animate(pane, nameof(FrameworkElement.MinWidth))", motion);
        Assert.Contains("FillBehavior.Stop", motion);
        Assert.Contains("_inlineMotion.Begin()", motion);
        Assert.DoesNotContain("TranslateX", motion);
        Assert.Contains("UnregisterPropertyChangedCallback(SplitView.IsPaneOpenProperty", source);
    }

    [Fact]
    public void Deferred_page_load_observes_startup_without_undoing_a_tray_stop()
    {
        var app = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "LLMGateway.App", "App.xaml.cs"));
        var page = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var loaded = page[page.IndexOf("private void Page_Loaded", StringComparison.Ordinal)..page.IndexOf("private void Page_Unloaded", StringComparison.Ordinal)];
        Assert.Contains("_session?.StopRequested == true", app);
        Assert.Contains("InitialGatewayTransition = StopAndRefreshAsync();", app);
        Assert.Contains("InitialGatewayTransition = StartGatewayAsync();", app);
        Assert.Contains(".GatewayStatusChanged += OnGatewayStatusChanged", loaded);
        Assert.Contains("await ((App)Application.Current).InitialGatewayTransition;", loaded);
        Assert.DoesNotContain("StartGatewayAsync(", loaded);
        Assert.Contains("await RestoreNavOrderAsync();", loaded);
        Assert.Contains("startGateway: StartGatewayAsync", app);
    }

    [Fact]
    public void Silent_launch_hands_off_the_existing_host_and_instance_without_restarting_them()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "LLMGateway.App");
        var program = File.ReadAllText(Path.Combine(root, "Program.cs"));
        var app = File.ReadAllText(Path.Combine(root, "App.xaml.cs"));
        Assert.Contains("!AutoStartManager.IsSilentLaunch(args)", program);
        Assert.Contains("/installer-shutdown", program);
        Assert.Contains("Instance.ActivateRequested += Open;", program);
        Assert.Contains("Instance.InstallerExitRequested += Quit;", program);
        Assert.Contains("if (session.Run()) StartXaml(session);", program);
        Assert.Contains("if (session?.Host is { } host)", app);
        Assert.Contains("_gateway = host;", app[..app.IndexOf("protected override void OnLaunched", StringComparison.Ordinal)]);
        Assert.Contains("_progressChecks = session.Checks;", app);
        Assert.Contains("_singleInstance = _session?.Instance ??", app);
        Assert.Contains("else if (_gateway is null)", app);
        Assert.Contains("_session?.Attach(OnSecondInstanceActivation, OnInstallerExitRequested);", app);
        Assert.Contains("mainWindow.EnsureMainPage();", app);
        Assert.Contains("_window.EnsureMainPage();", app);
    }

    [Fact]
    public void Automatic_webdav_sync_is_scheduled_and_stopped_by_the_app_not_the_deferred_page()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "LLMGateway.App");
        var program = File.ReadAllText(Path.Combine(root, "Program.cs"));
        var app = File.ReadAllText(Path.Combine(root, "App.xaml.cs"));
        var page = File.ReadAllText(Path.Combine(root, "MainPage.xaml.cs"));
        var settings = File.ReadAllText(Path.Combine(root, "MainPage.Sync.cs"));
        var controller = File.ReadAllText(Path.Combine(root, "WebDavAutoSyncController.cs"));
        Assert.Contains("WebDavSyncPanel.AutoSyncEnabledSettingKey", program);
        Assert.Contains("_ = InitializeWebDavAutoSyncAsync();", app);
        Assert.Contains("await sync.StopAsync();", app);
        Assert.DoesNotContain("_webDavAutoSyncTimer", page);
        Assert.Contains("autoSync?.Coordinator", settings);
        Assert.Contains("await autoSync.RefreshScheduleAsync();", settings);
        Assert.Contains("if (!_stopping && _running.IsCompleted)", controller);
        Assert.Contains("_shutdown.Cancel();", controller);
        Assert.Contains("await _running;", controller);
    }

    [Fact]
    public void Main_navigation_order_reset_is_in_window_settings_and_only_clears_main_order()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        var window = Assert.Single(doc.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "SettingsWindowPanel");
        var resetButton = Assert.Single(window.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "ResetMainNavigationOrderButton");
        Assert.Equal("ResetMainNavigationOrder_Click", (string?)resetButton.Attribute("Click"));
        var mcp = Assert.Single(doc.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "ConnectionsMcpTab");
        Assert.Equal("MCP", (string?)mcp.Attribute("Text"));
        Assert.Equal("mcp", (string?)mcp.Attribute("Tag"));

        var source = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        Assert.Contains("_defaultMainNavigationItems = RootNavView.MenuItems.OfType<NavigationViewItem>().ToArray();", source, StringComparison.Ordinal);
        var reset = source[source.IndexOf("private void ResetMainNavigationOrder_Click", StringComparison.Ordinal)..source.IndexOf("private async Task RestoreNavOrderAsync()", StringComparison.Ordinal)];
        Assert.Contains("await PersistMainNavigationOrderAsync(string.Empty);", reset, StringComparison.Ordinal);
        Assert.Contains("RootNavView.SelectedItem = selected;", reset, StringComparison.Ordinal);
        Assert.DoesNotContain("InspirationWindow", reset, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("inspiration|home|providers|racepools|usage|logs|keys|search|connections|skills|project-memory|settings|about")]
    [InlineData("home|providers|racepools|usage|logs|keys|search|connections|skills|project-memory|settings|about")]
    public void Fresh_and_legacy_default_profiles_get_the_new_default(string? saved)
        => Assert.Equal(DefaultTags, MainNavigationOrder.Resolve(saved, DefaultTags));

    [Fact]
    public void Quota_reset_reminder_has_its_own_switch_in_window_settings()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "LLMGateway.App");
        var doc = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        var panel = Assert.Single(doc.Descendants(), e => (string?)e.Attribute(Xaml + "Name") == "SettingsWindowPanel");
        var reminder = Assert.Single(panel.Descendants(), e =>
            (string?)e.Attribute("AutomationProperties.AutomationId") == "QuotaResetNotificationSwitch");

        Assert.Equal("ToggleSwitch", reminder.Name.LocalName);
        Assert.Equal("False", (string?)reminder.Attribute("IsEnabled"));
        Assert.Equal("QuotaResetNotificationSwitch_Loaded", (string?)reminder.Attribute("Loaded"));
        Assert.Equal("QuotaResetNotificationSwitch_Toggled", (string?)reminder.Attribute("Toggled"));
    }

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
        Assert.Equal(new[] { "Home", "Routes", "Connections", "Providers", "Projects", "Skills", "Search", "Keys", "Usage", "Settings", "About" }
                .Select(property => $"{{x:Bind LanguagePreference.Text.{property}, Mode=OneWay}}"),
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
        var expander = Named(markup, "StatisticsDiagnosticsExpander");
        Assert.Equal(ui + "Expander", expander.Name);
        Assert.Contains(expander, logPanel.Descendants());
        Assert.Equal("False", Value(expander, "IsExpanded"));
        Assert.Equal("按追溯码诊断", Value(expander, "Header"));
        Assert.Equal("StatisticsDiagnosticsExpander", Value(expander, "AutomationProperties.AutomationId"));
        Assert.Equal("StatisticsDiagnosticsExpander_Expanding", Value(expander, "Expanding"));
        Assert.Contains(Named(markup, "DiagnosticsLookupPanel"), expander.Descendants());
        Assert.DoesNotContain(Named(markup, "LogList"), expander.Descendants());
        Assert.Contains("list.ItemsSource = showLogs ? Logs : null;", ReadMainPageSource(), StringComparison.Ordinal);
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

    [Fact]
    public void Home_empty_state_remains_visible_and_port_tooltip_moves_to_key_page()
    {
        var markup = ReadMainPageXaml();
        var home = Named(markup, "HomeSection");
        var emptyHint = Named(markup, "RecentRequestsEmptyHint");
        Assert.Contains(emptyHint, home.Descendants());
        Assert.Equal("{x:Bind LanguagePreference.Text.NoRequests, Mode=OneWay}", Value(emptyHint, "Text"));
        var list = Named(markup, "RecentRequestList");
        Assert.Equal("Collapsed", Value(list, "Visibility"));
        Assert.Null(list.Attribute("Height"));
        Assert.Equal("360", Value(list, "MaxHeight"));
        Assert.DoesNotContain(home.Descendants(), node => Value(node, "Click") == "ChangeGatewayPortButton_Click");
        var port = Assert.Single(Named(markup, "KeysSection").Descendants(),
            node => Value(node, "Click") == "ChangeGatewayPortButton_Click");
        Assert.Equal("修改网关端口", Value(port, "ToolTipService.ToolTip"));
        var mainCode = ReadMainPageSource();
        Assert.Contains("_recentRequests.CollectionChanged += (_, _) => UpdateRecentRequestsVisibility();", mainCode, StringComparison.Ordinal);
        Assert.Contains("var isEmpty = _recentRequests.Count == 0;", mainCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Routing_and_connections_have_distinct_icons_and_log_rows_use_quiet_cost_text()
    {
        var markup = ReadMainPageXaml();
        var ui = markup.Root!.Name.Namespace;
        Assert.Equal("Shuffle", Value(Named(markup, "NavItemRacePools"), "Icon"));
        var connectionsIcon = Assert.Single(Named(markup, "NavItemConnections").Descendants(ui + "SymbolIcon"));
        Assert.Equal("Link", Value(connectionsIcon, "Symbol"));

        foreach (var list in new[] { Named(markup, "RecentRequestList"), Named(markup, "LogList") })
        {
            var cost = Assert.Single(list.Descendants(ui + "TextBlock"), node => Value(node, "Text") == "{x:Bind CostText}");
            Assert.Equal("{ThemeResource BodyStrongTextBlockStyle}", Value(cost, "Style"));
            var status = Assert.Single(list.Descendants(ui + "TextBlock"), node => Value(node, "Text") == "{x:Bind StatusText}");
            Assert.Equal("Center", Value(status, "VerticalAlignment"));
        }
        Assert.Contains("未发起上游请求", ReadMainPageSource(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cost_unknown_is_not_repeat_label_and_usage_dates_do_not_claim_a_fixed_local_offset()
    {
        var app = Path.Combine(RepositoryRoot(), "src", "LLMGateway.App");
        var usageMarkup = XDocument.Load(Path.Combine(app, "UsagePage.xaml"));
        var ui = usageMarkup.Root!.Name.Namespace;
        Assert.Contains(usageMarkup.Descendants(ui + "TextBlock"),
            node => Value(node, "Text") == "缓存命中率 / 节省（CNY）");
        var usageCode = File.ReadAllText(Path.Combine(app, "UsagePage.xaml.cs"));
        Assert.Contains("UsageCostText.Text = summary.EstimatedCost is", usageCode, StringComparison.Ordinal);
        Assert.Contains("summary.CacheHitRate is null && summary.CacheSavings is null", usageCode, StringComparison.Ordinal);
        Assert.Contains("TodayCostText.Text = summary.EstimatedCost is", ReadMainPageSource(), StringComparison.Ordinal);
        Assert.Contains("· 本地时间", usageCode, StringComparison.Ordinal);
        Assert.DoesNotContain("TimeZoneInfo.Local.StandardName", usageCode, StringComparison.Ordinal);
    }

    [Fact]
    public void About_copy_and_accessibility_keep_the_full_version_with_short_display_for_git_hex_only()
    {
        var markup = ReadMainPageXaml();
        var about = Named(markup, "AboutSection");
        Assert.Contains(Named(markup, "AboutCopyVersionButton"), about.Descendants());
        Assert.Equal("AboutCopyVersion_Click", Value(Named(markup, "AboutCopyVersionButton"), "Click"));
        Assert.Equal("{ThemeResource BodyStrongTextBlockStyle}", Value(Named(markup, "AboutGatewayStatusText"), "Style"));
        Assert.Contains(about.Descendants(), node => Value(node, "Text")?.Contains("Windows 账户", StringComparison.Ordinal) == true);

        var code = ReadMainPageSource();
        Assert.Contains("suffix.Length is not (40 or 64)", code, StringComparison.Ordinal);
        Assert.Contains("!char.IsAsciiHexDigit(c)", code, StringComparison.Ordinal);
        Assert.Contains("ToolTipService.SetToolTip(AboutVersionText, _aboutFullVersion);", code, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetName(AboutVersionText, \"版本 v\" + _aboutFullVersion);", code, StringComparison.Ordinal);
        Assert.Contains("package.SetText(_aboutFullVersion);", code, StringComparison.Ordinal);
    }

    private static string ReadMainPageSource()
        => File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));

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
