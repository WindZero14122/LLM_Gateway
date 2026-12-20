using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarBrowserLogicTests
{
    [Theory]
    [InlineData(" example.com/docs ", "https://example.com/docs")]
    [InlineData("localhost:8080", "https://localhost:8080/")]
    [InlineData("http://127.0.0.1:9090", "http://127.0.0.1:9090/")]
    public void Legacy_address_parser_keeps_web_address_normalization(string input, string expected)
    {
        Assert.True(SidebarBrowserAddress.TryParse(input, out var address));
        Assert.Equal(expected, address!.AbsoluteUri);
        Assert.True(SidebarBrowserAddress.IsWebAddress(address.AbsoluteUri));
    }

    [Theory]
    [InlineData("")]
    [InlineData("search phrase")]
    [InlineData("file:///C:/path")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:network")]
    [InlineData("https://name:password@example.com")]
    [InlineData("https://example.com\\path")]
    public void Legacy_address_parser_keeps_rejecting_non_web_inputs(string input)
    {
        Assert.False(SidebarBrowserAddress.TryParse(input, out _));
        Assert.False(SidebarBrowserAddress.IsWebAddress(input));
    }

    [Theory]
    [InlineData("https://example.com/path?q=1", "https://example.com/path?q=1")]
    [InlineData("example.com/docs", "https://example.com/docs")]
    [InlineData("localhost:5173", "http://localhost:5173/")]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080/")]
    public void Smart_address_resolver_keeps_valid_web_addresses(string input, string expected)
    {
        Assert.True(SidebarBrowserAddress.TryResolveUserInput(
            input, SidebarBrowserAddress.DefaultSearchUrlTemplate, out var target));
        Assert.Equal(expected, target!.AbsoluteUri);
    }

    [Theory]
    [InlineData("weather", "weather")]
    [InlineData("weather forecast", "weather%20forecast")]
    [InlineData("中文 搜索", "%E4%B8%AD%E6%96%87%20%E6%90%9C%E7%B4%A2")]
    public void Smart_address_resolver_searches_keywords_with_url_encoding(string input, string encoded)
    {
        Assert.True(SidebarBrowserAddress.TryResolveUserInput(
            input, SidebarBrowserAddress.DefaultSearchUrlTemplate, out var target));
        Assert.Equal($"?q={encoded}", target!.Query);
        Assert.Equal("www.bing.com", target.Host);
    }

    [Theory]
    [InlineData("file:///C:/secret.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:network")]
    [InlineData("ftp://example.com/file")]
    [InlineData("https://user:pass@example.com")]
    [InlineData("https://example.com\\path")]
    [InlineData("name:pass@example.com")]
    [InlineData("localhost:not-a-port")]
    public void Smart_address_resolver_never_searches_explicit_unsafe_or_invalid_schemes(string input)
        => Assert.False(SidebarBrowserAddress.TryResolveUserInput(
            input, SidebarBrowserAddress.DefaultSearchUrlTemplate, out _));

    [Fact]
    public void Smart_address_resolver_rejects_an_invalid_search_template()
        => Assert.False(SidebarBrowserAddress.TryResolveUserInput("ordinary words", "file:///{0}", out _));

    [Fact]
    public void Toolbar_locks_override_hover_and_keep_the_toolbar_expanded()
    {
        var unlocked = CreateToolbarSignals();
        var locks = new[]
        {
            unlocked with { IsPinned = true },
            unlocked with { HasActivePage = false },
            unlocked with { HasStatusBanner = true },
            unlocked with { IsAddressBoxFocused = true },
            unlocked with { IsFlyoutOpen = true },
            unlocked with { IsFindBarOpen = true }
        };

        foreach (var locked in locks)
        {
            var state = new SidebarBrowserToolbarState();
            Assert.True(state.Update(unlocked, TimeSpan.Zero));
            Assert.False(state.Update(unlocked, SidebarBrowserToolbarState.DefaultCollapseDelay));
            Assert.True(state.Update(locked, TimeSpan.FromMilliseconds(400)));
            Assert.True(state.Update(unlocked, TimeSpan.FromMilliseconds(500)));
            Assert.True(state.Update(unlocked, TimeSpan.FromMilliseconds(799)));
            Assert.False(state.Update(unlocked, TimeSpan.FromMilliseconds(800)));
        }
    }

    [Fact]
    public void Toolbar_expands_on_hover_and_collapses_after_exact_delay()
    {
        var state = new SidebarBrowserToolbarState();
        var signals = CreateToolbarSignals();
        Assert.True(state.Update(signals, TimeSpan.Zero));
        Assert.False(state.Update(signals, TimeSpan.FromMilliseconds(300)));

        var hoveredTrigger = signals with { IsPointerOnTrigger = true };
        Assert.False(state.Update(hoveredTrigger, TimeSpan.FromMilliseconds(301)));
        Assert.True(state.IsDwellPending);
        Assert.Equal(TimeSpan.FromMilliseconds(200), state.GetRemainingDwellDelay(TimeSpan.FromMilliseconds(301)));
        Assert.False(state.Update(hoveredTrigger, TimeSpan.FromMilliseconds(400), collapseImmediately: true));
        Assert.False(state.Update(hoveredTrigger, TimeSpan.FromMilliseconds(500)));
        Assert.Equal(TimeSpan.FromMilliseconds(1), state.GetRemainingDwellDelay(TimeSpan.FromMilliseconds(500)));

        // Leaving before dwell completes cancels expansion.
        Assert.False(state.Update(signals, TimeSpan.FromMilliseconds(500)));
        Assert.False(state.IsDwellPending);
        Assert.Null(state.GetRemainingDwellDelay(TimeSpan.FromMilliseconds(500)));

        // Completing dwell expands the toolbar; leaving collapses after DefaultCollapseDelay.
        Assert.False(state.Update(hoveredTrigger, TimeSpan.FromMilliseconds(510)));
        Assert.True(state.Update(hoveredTrigger, TimeSpan.FromMilliseconds(710)));
        Assert.False(state.IsDwellPending);
        Assert.True(state.Update(signals, TimeSpan.FromMilliseconds(720)));
        Assert.Equal(TimeSpan.FromMilliseconds(299), state.GetRemainingCollapseDelay(TimeSpan.FromMilliseconds(721)));
        Assert.True(state.Update(signals, TimeSpan.FromMilliseconds(1019)));
        Assert.False(state.Update(signals, TimeSpan.FromMilliseconds(1020)));
        Assert.Null(state.GetRemainingCollapseDelay(TimeSpan.FromMilliseconds(1020)));
    }

    [Fact]
    public void Toolbar_reentry_cancels_pending_collapse()
    {
        var state = new SidebarBrowserToolbarState();
        var signals = CreateToolbarSignals();
        state.Update(signals, TimeSpan.Zero);
        Assert.False(state.Update(signals, TimeSpan.FromMilliseconds(300)));

        // Hovering the toolbar area while collapsed never expands it.
        Assert.False(state.Update(signals with { IsPointerInToolbar = true }, TimeSpan.FromMilliseconds(350)));

        // Expand via hamburger dwell.
        Assert.False(state.Update(signals with { IsPointerOnTrigger = true }, TimeSpan.FromMilliseconds(400)));
        Assert.True(state.Update(signals with { IsPointerOnTrigger = true }, TimeSpan.FromMilliseconds(600)));

        // Crossing gap from hamburger to toolbar within DefaultCollapseDelay keeps toolbar open.
        Assert.True(state.Update(signals, TimeSpan.FromMilliseconds(620)));
        Assert.True(state.Update(signals with { IsPointerInToolbar = true }, TimeSpan.FromMilliseconds(750)));
        Assert.Null(state.GetRemainingCollapseDelay(TimeSpan.FromMilliseconds(750)));

        // Moving back from toolbar to hamburger never collapses or re-dwells.
        Assert.True(state.Update(signals, TimeSpan.FromMilliseconds(800)));
        Assert.True(state.Update(signals with { IsPointerOnTrigger = true }, TimeSpan.FromMilliseconds(950)));
        Assert.False(state.IsDwellPending);
        Assert.True(state.Update(signals, TimeSpan.FromMilliseconds(1000)));
        Assert.False(state.Update(signals, TimeSpan.FromMilliseconds(1300)));
    }

    [Fact]
    public void Settings_round_trip_all_persisted_browser_preferences()
    {
        var settings = new SidebarBrowserSettings
        {
            StartupMode = SidebarBrowserStartupMode.RestoreLastSession,
            HomePageUrl = "https://home.example.com",
            ProjectHomePages = new Dictionary<string, string> { ["project-1"] = "https://project.example.com" },
            ProjectStartupModes = new Dictionary<string, SidebarBrowserStartupMode>
            {
                ["project-1"] = SidebarBrowserStartupMode.HomePage
            },
            RecentTabs =
            [
                new SidebarBrowserTab("tab-1", "First", "https://first.example.com", true),
                new SidebarBrowserTab("tab-2", "Second", "")
            ],
            RecentActiveTabId = "tab-2",
            ToolbarPinnedByDefault = true,
            SearchUrlTemplate = "https://www.google.com/search?q={0}",
            Bookmarks =
            [
                new SidebarBrowserBookmark("Global", "https://global.example.com", SidebarBrowserBookmarkScope.Global),
                new SidebarBrowserBookmark("Project", "https://project.example.com", SidebarBrowserBookmarkScope.Project, "project-1")
            ],
            History = [new SidebarBrowserHistoryEntry("Recent", "https://recent.example.com", DateTimeOffset.UnixEpoch)],
            DefaultZoomFactor = 1.25,
            DomainZoomFactors = new Dictionary<string, double> { ["example.com"] = 1.5 },
            UseMobileUserAgent = true
        };

        var json = settings.ToJson();
        var restored = SidebarBrowserSettings.FromJson(json);

        Assert.Equal(SidebarBrowserStartupMode.RestoreLastSession, restored.StartupMode);
        Assert.Equal("https://home.example.com/", restored.HomePageUrl);
        Assert.Equal("https://project.example.com/", restored.ProjectHomePages["project-1"]);
        Assert.Equal(SidebarBrowserStartupMode.HomePage, restored.ProjectStartupModes["project-1"]);
        Assert.Equal("tab-2", restored.RecentActiveTabId);
        Assert.Equal(2, restored.RecentTabs.Count);
        Assert.True(restored.RecentTabs[0].IsPinned);
        Assert.True(restored.ToolbarPinnedByDefault);
        Assert.Equal("https://www.google.com/search?q={0}", restored.SearchUrlTemplate);
        Assert.Equal(2, restored.Bookmarks.Count);
        Assert.Equal(SidebarBrowserBookmarkScope.Project, restored.Bookmarks[1].Scope);
        Assert.Single(restored.History);
        Assert.Equal(1.25, restored.DefaultZoomFactor);
        Assert.Equal(1.5, restored.GetZoomFactor("https://example.com/page"));
        Assert.True(restored.UseMobileUserAgent);
        Assert.DoesNotContain("cookie", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Settings_limit_history_to_50_most_recent_unique_web_addresses()
    {
        var settings = new SidebarBrowserSettings();
        for (var index = 0; index < 60; index++)
            settings.RecordHistory(
                $"https://page{index}.example.com/", $"Page {index}", DateTimeOffset.UnixEpoch.AddMinutes(index));
        settings.RecordHistory("javascript:alert(1)", "Unsafe", DateTimeOffset.UtcNow);

        var restored = SidebarBrowserSettings.FromJson(settings.ToJson());

        Assert.Equal(SidebarBrowserSettings.MaxHistoryEntries, restored.History.Count);
        Assert.Equal("https://page59.example.com/", restored.History[0].Url);
        Assert.DoesNotContain(restored.History, entry => entry.Url.Contains("page0.", StringComparison.Ordinal));
    }

    [Fact]
    public void Settings_prioritize_valid_project_home_page_over_global_mode()
    {
        var settings = new SidebarBrowserSettings
        {
            StartupMode = SidebarBrowserStartupMode.HomePage,
            HomePageUrl = "https://global.example.com",
            ProjectHomePages = new Dictionary<string, string>
            {
                ["project-a"] = "https://project.example.com"
            }
        };

        var target = SidebarBrowserSettings.ResolveStartupTarget(settings, "project-a");

        Assert.Equal(SidebarBrowserStartupMode.HomePage, target.Mode);
        Assert.Equal("https://project.example.com/", target.TargetUri!.AbsoluteUri);
    }

    [Fact]
    public void Settings_fall_back_to_quick_start_for_invalid_home_page()
    {
        var settings = SidebarBrowserSettings.FromJson(
            "{\"StartupMode\":\"homePage\",\"HomePageUrl\":\"javascript:alert(1)\"}");

        var target = SidebarBrowserSettings.ResolveStartupTarget(settings, null);

        Assert.Equal(SidebarBrowserStartupMode.QuickStart, target.Mode);
        Assert.Null(target.TargetUri);
    }

    [Fact]
    public void Settings_restore_last_session_and_default_to_quick_start_when_empty()
    {
        var settings = new SidebarBrowserSettings
        {
            StartupMode = SidebarBrowserStartupMode.RestoreLastSession,
            RecentTabs = [new SidebarBrowserTab("tab-1", "Saved", "https://saved.example.com")],
            RecentActiveTabId = "tab-1"
        };

        var restored = SidebarBrowserSettings.ResolveStartupTarget(settings, null);
        var empty = SidebarBrowserSettings.ResolveStartupTarget(new SidebarBrowserSettings
        {
            StartupMode = SidebarBrowserStartupMode.RestoreLastSession
        }, null);

        Assert.Equal(SidebarBrowserStartupMode.RestoreLastSession, restored.Mode);
        Assert.Single(restored.Tabs);
        Assert.Equal("tab-1", restored.ActiveTabId);
        Assert.Equal(SidebarBrowserStartupMode.QuickStart, empty.Mode);
    }

    [Fact]
    public void Settings_project_modes_override_homepage_and_global_mode_with_safe_fallbacks()
    {
        var settings = SidebarBrowserSettings.FromJson(
            "{\"StartupMode\":\"homePage\",\"HomePageUrl\":\"https://global.example.com\"," +
            "\"ProjectHomePages\":{\"project-quick\":\"https://quick.example.com\"," +
            "\"project-home\":\"https://project.example.com\",\"project-invalid\":\"javascript:alert(1)\"}," +
            "\"ProjectStartupModes\":{\"project-quick\":\"quickStart\",\"project-home\":\"homePage\"," +
            "\"project-restore\":\"restoreLastSession\",\"project-invalid\":\"homePage\"}," +
            "\"RecentTabs\":[{\"Id\":\"saved\",\"Title\":\"Saved\",\"Url\":\"https://saved.example.com\"}]," +
            "\"RecentActiveTabId\":\"saved\"}");

        var quickStart = SidebarBrowserSettings.ResolveStartupTarget(settings, "project-quick");
        var homePage = SidebarBrowserSettings.ResolveStartupTarget(settings, "project-home");
        var restore = SidebarBrowserSettings.ResolveStartupTarget(settings, "project-restore");
        var invalidHomePage = SidebarBrowserSettings.ResolveStartupTarget(settings, "project-invalid");

        Assert.Equal(SidebarBrowserStartupMode.QuickStart, quickStart.Mode);
        Assert.Null(quickStart.TargetUri);
        Assert.Equal(SidebarBrowserStartupMode.HomePage, homePage.Mode);
        Assert.Equal("https://project.example.com/", homePage.TargetUri!.AbsoluteUri);
        Assert.Equal(SidebarBrowserStartupMode.RestoreLastSession, restore.Mode);
        Assert.Single(restore.Tabs);
        Assert.Equal("saved", restore.ActiveTabId);
        Assert.Equal(SidebarBrowserStartupMode.QuickStart, invalidHomePage.Mode);
        Assert.Null(invalidHomePage.TargetUri);
    }

    [Fact]
    public void Settings_project_home_page_override_is_used_only_without_project_mode()
    {
        var settings = new SidebarBrowserSettings
        {
            StartupMode = SidebarBrowserStartupMode.RestoreLastSession,
            ProjectHomePages = new Dictionary<string, string>
            {
                ["project-a"] = "https://project.example.com"
            },
            RecentTabs = [new SidebarBrowserTab("saved", "Saved", "https://saved.example.com")]
        };

        var projectOverride = SidebarBrowserSettings.ResolveStartupTarget(settings, "project-a");
        settings.ProjectStartupModes["project-a"] = SidebarBrowserStartupMode.QuickStart;
        var explicitMode = SidebarBrowserSettings.ResolveStartupTarget(settings, "project-a");

        Assert.Equal("https://project.example.com/", projectOverride.TargetUri!.AbsoluteUri);
        Assert.Equal(SidebarBrowserStartupMode.QuickStart, explicitMode.Mode);
        Assert.Null(explicitMode.TargetUri);
    }

    [Fact]
    public void Settings_tolerate_malformed_json_and_bad_individual_values()
    {
        var malformed = SidebarBrowserSettings.FromJson("{invalid-json");
        var partial = SidebarBrowserSettings.FromJson(
            "{\"StartupMode\":\"future-mode\",\"ToolbarPinnedByDefault\":true,\"History\":42," +
            "\"ProjectStartupModes\":{\"project-a\":\"future-mode\",\" project-b \":\"quickStart\"}}");

        Assert.Equal(SidebarBrowserStartupMode.QuickStart, malformed.StartupMode);
        Assert.Equal(SidebarBrowserStartupMode.QuickStart, partial.StartupMode);
        Assert.True(partial.ToolbarPinnedByDefault);
        Assert.Empty(partial.History);
        Assert.Single(partial.ProjectStartupModes);
        Assert.Equal(SidebarBrowserStartupMode.QuickStart, partial.ProjectStartupModes["project-b"]);
    }

    [Fact]
    public void Settings_clamp_zoom_and_keep_global_and_project_bookmark_groups()
    {
        var settings = SidebarBrowserSettings.FromJson(
            "{\"DefaultZoomFactor\":8,\"DomainZoomFactors\":{\"example.com\":0.1}," +
            "\"Bookmarks\":[{\"Title\":\"Global\",\"Url\":\"https://global.example.com\",\"Scope\":\"global\"}," +
            "{\"Title\":\"Bad project\",\"Url\":\"https://project.example.com\",\"Scope\":\"project\"}]}");

        Assert.Equal(SidebarBrowserSettings.MaximumZoomFactor, settings.DefaultZoomFactor);
        Assert.Equal(SidebarBrowserSettings.MinimumZoomFactor, settings.GetZoomFactor("https://example.com"));
        Assert.Single(settings.Bookmarks);
        Assert.Equal(SidebarBrowserBookmarkScope.Global, settings.Bookmarks[0].Scope);
    }

    [Fact]
    public void Tab_store_enforces_capacity_and_updates_tab_metadata()
    {
        var store = new SidebarBrowserTabStore();
        var created = new List<SidebarBrowserTab> { store.ActiveTab! };
        for (var index = 1; index < SidebarBrowserTabStore.MaxTabs; index++)
        {
            Assert.True(store.TryCreateTab(out var tab, $"https://tab{index}.example.com", $"Tab {index}"));
            created.Add(tab!);
        }

        Assert.Equal(SidebarBrowserTabStore.MaxTabs, store.Tabs.Count);
        Assert.False(store.TryCreateTab(out _));
        Assert.True(store.TryUpdateTab(created[0].Id, "Updated", "https://updated.example.com", isPinned: true));
        Assert.Equal("Updated", store.Tabs[0].Title);
        Assert.Equal("https://updated.example.com/", store.Tabs[0].Url);
        Assert.True(store.Tabs[0].IsPinned);
    }

    [Fact]
    public void Tab_store_switches_and_selects_the_neighbor_when_active_tab_closes()
    {
        var store = new SidebarBrowserTabStore();
        var first = store.ActiveTab!;
        Assert.True(store.TryCreateTab(out var second, "https://second.example.com"));
        Assert.True(store.TryCreateTab(out var third, "https://third.example.com"));
        Assert.True(store.TryActivate(second!.Id));

        Assert.True(store.TryClose(second.Id, out var closed));
        Assert.Equal(second.Id, closed!.Id);
        Assert.Equal(third!.Id, store.ActiveTabId);
        Assert.True(store.TryClose(third.Id, out _));
        Assert.Equal(first.Id, store.ActiveTabId);
    }

    [Fact]
    public void WebView_release_unsubscribes_core_events_for_closed_tabs_and_window_shutdown()
    {
        var repoRoot = FindRepositoryRoot();
        var pageSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var windowSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml.cs"));
        var createWebView = ExtractSection(
            pageSource,
            "private async Task CreateWebViewAsync(",
            "private Task<CoreWebView2Environment> GetEnvironmentAsync()");
        var releaseWebView = ExtractSection(
            pageSource,
            "private void ReleaseWebView(WebView2 webView)",
            "private void InitializeFlyouts()");
        var closeTab = ExtractSection(
            pageSource,
            "private void CloseTab(string tabId)",
            "private void RestoreTabs(");
        var shutdown = ExtractSection(
            pageSource,
            "internal void Shutdown()",
            "private void ReleaseWebView(WebView2 webView)");
        var windowClosed = ExtractSection(
            windowSource,
            "Closed += (_, _) =>",
            "PageContent.AlwaysOnTopChanged +=");

        foreach (var (eventName, handlerName) in new[]
        {
            ("NavigationStarting", "navigationStartingHandler"),
            ("FrameNavigationStarting", "frameNavigationStartingHandler"),
            ("NavigationCompleted", "navigationCompletedHandler"),
            ("SourceChanged", "sourceChangedHandler"),
            ("HistoryChanged", "historyChangedHandler"),
            ("DocumentTitleChanged", "documentTitleChangedHandler"),
            ("Find.MatchCountChanged", "findMatchCountChangedHandler"),
            ("Find.ActiveMatchIndexChanged", "findActiveMatchIndexChangedHandler"),
            ("NewWindowRequested", "newWindowRequestedHandler"),
            ("LaunchingExternalUriScheme", "launchingExternalUriSchemeHandler"),
            ("ProcessFailed", "processFailedHandler")
        })
        {
            Assert.Contains($"core.{eventName} += {handlerName};", createWebView, StringComparison.Ordinal);
            Assert.Contains($"core.{eventName} -= {handlerName}", createWebView, StringComparison.Ordinal);
        }

        Assert.Contains("foreach (var detachHandler in detachHandlers)", releaseWebView, StringComparison.Ordinal);
        Assert.Contains("TryCleanup(detachHandler);", releaseWebView, StringComparison.Ordinal);
        Assert.Contains("webView.KeyDown -= WebView_KeyDown", releaseWebView, StringComparison.Ordinal);
        Assert.Contains("webView.PreviewKeyDown -= WebView_KeyDown", releaseWebView, StringComparison.Ordinal);
        Assert.Contains("TryCleanup(webView.KeyboardAccelerators.Clear)", releaseWebView, StringComparison.Ordinal);
        Assert.Contains("TryCleanup(webView.Close);", releaseWebView, StringComparison.Ordinal);
        Assert.Contains("catch (Exception exception)", releaseWebView, StringComparison.Ordinal);
        Assert.True(releaseWebView.IndexOf("TryCleanup(detachHandler);", StringComparison.Ordinal) <
                    releaseWebView.IndexOf("TryCleanup(webView.Close);", StringComparison.Ordinal));
        Assert.Contains("ReleaseWebView(webView);", closeTab, StringComparison.Ordinal);
        Assert.Contains("ReleaseWebView(webView);", shutdown, StringComparison.Ordinal);
        Assert.Contains("Unloaded += (_, _) => Shutdown();", pageSource, StringComparison.Ordinal);
        Assert.Contains("BrowserPageContent.Shutdown();", windowClosed, StringComparison.Ordinal);
        Assert.Equal(1, pageSource.Split("TryCleanup(webView.Close)", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Tab_store_serializes_and_restores_active_tab_and_pinned_state()
    {
        var store = new SidebarBrowserTabStore();
        Assert.True(store.TryCreateTab(out var second, "https://saved.example.com", "Saved"));
        Assert.True(store.TryUpdateTab(second!.Id, isPinned: true));

        var restored = SidebarBrowserTabStore.FromJson(store.ToJson());

        Assert.Equal(store.ActiveTabId, restored.ActiveTabId);
        Assert.Equal(store.Tabs, restored.Tabs);
        Assert.True(restored.ActiveTab!.IsPinned);
    }

    [Fact]
    public void Tab_store_restore_caps_capacity_skips_unsafe_and_selects_valid_fallback()
    {
        var tabs = Enumerable.Range(0, 10)
            .Select(index => new SidebarBrowserTab($"tab-{index}", $"Tab {index}", $"https://tab{index}.example.com"))
            .Append(new SidebarBrowserTab("unsafe", "Unsafe", "file:///C:/secret"));

        var store = SidebarBrowserTabStore.Restore(tabs, "missing-id");

        Assert.Equal(SidebarBrowserTabStore.MaxTabs, store.Tabs.Count);
        Assert.Equal("tab-0", store.ActiveTabId);
        Assert.DoesNotContain(store.Tabs, tab => tab.Id == "unsafe");
    }

    [Fact]
    public void Tab_store_rejects_unsafe_urls_for_new_tabs_and_updates()
    {
        var store = new SidebarBrowserTabStore();
        Assert.False(store.TryCreateTab(out _, "javascript:alert(1)"));
        Assert.False(store.TryUpdateTab(store.ActiveTabId, url: "https://user:pass@example.com"));
        Assert.Equal(string.Empty, store.ActiveTab!.Url);
    }

    [Fact]
    public void Hover_tracker_never_drops_hover_when_crossing_between_trigger_and_toolbar()
    {
        var tracker = new SidebarBrowserHoverTracker();
        tracker.EnterTrigger();
        Assert.True(tracker.IsPointerOver);
        Assert.True(tracker.IsPointerOnTrigger);

        // Pointer enters toolbar before exiting hamburger trigger.
        tracker.EnterToolbar();
        tracker.ExitTrigger();
        Assert.True(tracker.IsPointerOver);
        Assert.True(tracker.IsPointerInToolbar);

        // Pointer leaves toolbar back onto hamburger trigger.
        tracker.EnterTrigger();
        tracker.ExitToolbar();
        Assert.True(tracker.IsPointerOver);

        tracker.ExitTrigger();
        Assert.False(tracker.IsPointerOver);
    }

    [Fact]
    public void Manual_toolbar_dismissal_overrides_locks_and_hover_until_a_new_reveal()
    {
        var state = new SidebarBrowserToolbarState();
        var hovered = CreateToolbarSignals() with { IsPointerOnTrigger = true };
        state.SetManualVisibility(false);
        Assert.False(state.Update(hovered with { IsAddressBoxFocused = true, IsPinned = true }, TimeSpan.Zero));
        Assert.False(state.Update(hovered, TimeSpan.FromSeconds(2)));
        Assert.Null(state.GetRemainingDwellDelay(TimeSpan.FromSeconds(2)));

        state.ClearManualDismissal();
        Assert.False(state.Update(hovered, TimeSpan.FromSeconds(3)));
        Assert.True(state.Update(hovered, TimeSpan.FromSeconds(3) + SidebarBrowserToolbarState.DefaultDwellDelay));

        state.SetManualVisibility(true);
        Assert.True(state.Update(CreateToolbarSignals(), TimeSpan.FromSeconds(4), collapseImmediately: true));
        state.ResetManualVisibility();
        Assert.False(state.Update(CreateToolbarSignals(), TimeSpan.FromSeconds(5), collapseImmediately: true));
    }

    [Theory]
    [InlineData(true, true, nameof(SidebarBrowserAddressEscapeAction.CloseSuggestionList))]
    [InlineData(true, false, nameof(SidebarBrowserAddressEscapeAction.CloseSuggestionList))]
    [InlineData(false, true, nameof(SidebarBrowserAddressEscapeAction.CollapseToolbar))]
    [InlineData(false, false, nameof(SidebarBrowserAddressEscapeAction.None))]
    public void Address_escape_action_closes_suggestions_before_collapsing_toolbar(
        bool isSuggestionListOpen,
        bool isToolbarOpen,
        string expectedAction)
        => Assert.Equal(
            Enum.Parse<SidebarBrowserAddressEscapeAction>(expectedAction),
            SidebarBrowserToolbarState.ResolveAddressEscapeAction(isSuggestionListOpen, isToolbarOpen));

    [Fact]
    public void Manual_open_then_address_focus_and_escape_closes_toolbar_and_restores_hover_on_new_reveal()
    {
        var state = new SidebarBrowserToolbarState();
        var signals = CreateToolbarSignals();
        Assert.True(state.Update(signals, TimeSpan.Zero));
        Assert.False(state.Update(signals, SidebarBrowserToolbarState.DefaultCollapseDelay));

        // Simulate clicking hamburger to open toolbar manually, then focusing the address box.
        state.SetManualVisibility(true);
        Assert.True(state.Update(signals with { IsAddressBoxFocused = true }, TimeSpan.FromSeconds(1)));

        // Simulate Escape from AddressBox: CollapseFromEscape sets manual visibility false and clears focus/hover.
        state.SetManualVisibility(false);
        Assert.False(state.Update(signals with { IsAddressBoxFocused = true, IsPinned = true, IsPointerOnTrigger = true },
            TimeSpan.FromSeconds(2)));

        // Re-entering hamburger clears manual dismissal and restores dwell hover expansion.
        state.ClearManualDismissal();
        var hovered = signals with { IsPointerOnTrigger = true };
        Assert.False(state.Update(hovered, TimeSpan.FromSeconds(3)));
        Assert.True(state.Update(hovered, TimeSpan.FromSeconds(3) + SidebarBrowserToolbarState.DefaultDwellDelay));

        // Clicking hamburger again when open can toggle closed, and clicking when closed opens manually.
        state.SetManualVisibility(false);
        Assert.False(state.Update(hovered, TimeSpan.FromSeconds(4)));
        state.SetManualVisibility(true);
        Assert.True(state.Update(signals, TimeSpan.FromSeconds(5), collapseImmediately: true));
    }

    [Fact]
    public void Address_box_escape_closes_suggestions_or_collapses_manually_opened_toolbar_preserving_keyboard_paths()
    {
        var repoRoot = FindRepositoryRoot();
        var browserXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml"));
        var browserCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var doc = XDocument.Parse(browserXaml);
        var ns = doc.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var addressBox = doc.Descendants(ns + "AutoSuggestBox")
            .Single(el => (string?)el.Attribute(x + "Name") == "AddressBox");
        Assert.Equal("AddressBox_PreviewKeyDown", (string?)addressBox.Attribute("PreviewKeyDown"));
        Assert.Equal("AddressBox_KeyDown", (string?)addressBox.Attribute("KeyDown"));

        var addressPreviewKeyDown = ExtractSection(
            browserCode,
            "private void AddressBox_PreviewKeyDown(",
            "private void AddressBox_KeyDown(");

        Assert.Contains("if (e.Handled || e.Key != VirtualKey.Escape) return;", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserToolbarState.ResolveAddressEscapeAction(", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.Contains("AddressBox.IsSuggestionListOpen", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.Contains("IsToolbarLogicallyOpen", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.DoesNotContain("ToolbarPopup.IsOpen", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.Contains("e.Handled = true;", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.Contains("AddressBox.IsSuggestionListOpen = false;", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.Contains("CollapseFromEscape();", addressPreviewKeyDown, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateToolbarState(collapseImmediately: true)", addressPreviewKeyDown, StringComparison.Ordinal);

        var addressKeyDown = ExtractSection(
            browserCode,
            "private void AddressBox_KeyDown(",
            "private void AddressBox_SuggestionChosen(");

        Assert.Contains("if (e.Key != VirtualKey.Enter) return;", addressKeyDown, StringComparison.Ordinal);
        Assert.Contains("NavigateCurrentAsync(AddressBox.Text)", addressKeyDown, StringComparison.Ordinal);
        Assert.DoesNotContain("VirtualKey.Escape", addressKeyDown, StringComparison.Ordinal);

        Assert.Contains("private void AddressBox_QuerySubmitted(", browserCode, StringComparison.Ordinal);
        Assert.Contains("private void AddressBox_SuggestionChosen(", browserCode, StringComparison.Ordinal);
        Assert.Contains("private void AddressBox_TextChanged(", browserCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Browser_xaml_overlays_full_width_actions_without_a_toolbar_row_in_the_viewport()
    {
        var repoRoot = FindRepositoryRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml");
        var codePath = Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs");
        var xamlText = File.ReadAllText(xamlPath);
        var codeText = File.ReadAllText(codePath);
        var doc = XDocument.Parse(xamlText);
        var ns = doc.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var browserLayer = doc.Descendants(ns + "Grid")
            .Single(el => (string?)el.Attribute(x + "Name") == "BrowserLayer");
        Assert.Null(browserLayer.Attribute("RowDefinitions"));

        var browserHost = doc.Descendants(ns + "Grid")
            .Single(el => (string?)el.Attribute(x + "Name") == "BrowserHost");
        Assert.Same(browserLayer, browserHost.Parent);
        Assert.Null(browserHost.Attribute("Grid.Row"));

        var topBarContainer = doc.Descendants(ns + "Grid")
            .Single(el => (string?)el.Attribute(x + "Name") == "TopBarContainer");
        Assert.Equal(ns + "Popup", topBarContainer.Parent!.Name);
        Assert.Same(browserLayer, topBarContainer.Parent.Parent);
        Assert.Equal("False", (string?)topBarContainer.Parent.Attribute("IsLightDismissEnabled"));
        Assert.Equal("False", (string?)topBarContainer.Parent.Attribute("ShouldConstrainToRootBounds"));
        Assert.Contains("TopBarContainer.Width = Math.Max(0, e.NewSize.Width - _toolbarInsets.Left - _toolbarInsets.Right);", codeText, StringComparison.Ordinal);
        Assert.Contains("ToolbarPopup.HorizontalOffset = _toolbarInsets.Left;", codeText, StringComparison.Ordinal);
        Assert.Contains("TopBarContainer.Clip = new RectangleGeometry", codeText, StringComparison.Ordinal);
        Assert.Contains("TopBarContainer.MaxHeight = e.NewSize.Height;", codeText, StringComparison.Ordinal);
        Assert.Contains("isExpanded && _pendingBrowserDialogs == 0", codeText, StringComparison.Ordinal);
        Assert.Equal("Transparent", (string?)topBarContainer.Attribute("Background"));
        var toolbarBorder = topBarContainer.Elements(ns + "Border").Single();
        Assert.Equal("{ThemeResource SidebarBrowserToolbarBackgroundBrush}", (string?)toolbarBorder.Attribute("Background"));
        Assert.Null(toolbarBorder.Attribute("Opacity"));
        Assert.Equal("0,0,12,12", (string?)toolbarBorder.Attribute("CornerRadius"));
        Assert.Null(toolbarBorder.Attribute("BorderThickness"));
        Assert.Null(toolbarBorder.Attribute("BorderBrush"));

        var themeDictionaries = doc.Descendants(ns + "ResourceDictionary.ThemeDictionaries").Single();
        var lightDict = themeDictionaries.Elements(ns + "ResourceDictionary")
            .Single(el => (string?)el.Attribute(x + "Key") == "Light");
        var darkDict = themeDictionaries.Elements(ns + "ResourceDictionary")
            .Single(el => (string?)el.Attribute(x + "Key") == "Dark");
        var highContrastDict = themeDictionaries.Elements(ns + "ResourceDictionary")
            .Single(el => (string?)el.Attribute(x + "Key") == "HighContrast");

        var lightBrush = lightDict.Elements(ns + "SolidColorBrush")
            .Single(el => (string?)el.Attribute(x + "Key") == "SidebarBrowserToolbarBackgroundBrush");
        Assert.Equal("{ThemeResource SolidBackgroundFillColorBase}", (string?)lightBrush.Attribute("Color"));
        Assert.Equal("0.82", (string?)lightBrush.Attribute("Opacity"));

        var darkBrush = darkDict.Elements(ns + "SolidColorBrush")
            .Single(el => (string?)el.Attribute(x + "Key") == "SidebarBrowserToolbarBackgroundBrush");
        Assert.Equal("{ThemeResource SolidBackgroundFillColorBase}", (string?)darkBrush.Attribute("Color"));
        Assert.Equal("0.82", (string?)darkBrush.Attribute("Opacity"));

        var hcBrush = highContrastDict.Elements(ns + "SolidColorBrush")
            .Single(el => (string?)el.Attribute(x + "Key") == "SidebarBrowserToolbarBackgroundBrush");
        Assert.Equal("{ThemeResource SystemColorWindowColor}", (string?)hcBrush.Attribute("Color"));
        Assert.Null(hcBrush.Attribute("Opacity"));

        var foregroundHost = toolbarBorder.Element(ns + "Grid")!;
        var blurLayer = foregroundHost.Elements().First();
        Assert.Equal(ns + "Border", blurLayer.Name);
        Assert.Equal("ToolbarBlurLayer", (string?)blurLayer.Attribute(x + "Name"));
        Assert.Equal("False", (string?)blurLayer.Attribute("IsHitTestVisible"));
        Assert.Equal("{Binding CornerRadius, ElementName=TopBarOverlay}", (string?)blurLayer.Attribute("CornerRadius"));
        Assert.Null(foregroundHost.Element(ns + "Grid")!.Attribute("Opacity"));

        var translateTransform = toolbarBorder
            .Element(ns + "Border.RenderTransform")!
            .Element(ns + "TranslateTransform");
        Assert.NotNull(translateTransform);
        Assert.Equal("TopBarOverlayTransform", (string?)translateTransform!.Attribute(x + "Name"));

        var actions = toolbarBorder.Descendants(ns + "StackPanel")
            .Single(el => (string?)el.Attribute(x + "Name") == "BrowserActions");
        Assert.Equal(ns + "Grid", actions.Parent!.Name);
        Assert.Equal("3", (string?)actions.Attribute("Grid.Row"));
        Assert.Empty(toolbarBorder.Descendants(ns + "ScrollViewer"));
        Assert.DoesNotContain("MaxHeight=\"355\"", xamlText, StringComparison.Ordinal);

        var quickStart = doc.Descendants(ns + "Grid")
            .Single(el => (string?)el.Attribute(x + "Name") == "QuickStartOverlay");
        Assert.NotEmpty(quickStart.Descendants(ns + "ScrollViewer"));

        var allNames = doc.Descendants()
            .Select(el => (string?)el.Attribute(x + "Name"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("ForwardButton", allNames);
        Assert.DoesNotContain("MoreButton", allNames);
        Assert.DoesNotContain("TopHotZone", allNames);
        Assert.DoesNotContain("HotZoneHint", allNames);
        Assert.DoesNotContain("TopHotZone", xamlText, StringComparison.Ordinal);
        Assert.DoesNotContain("HotZoneHint", xamlText, StringComparison.Ordinal);
        Assert.DoesNotContain("SidebarBrowserTopHotZone", xamlText, StringComparison.Ordinal);
        Assert.DoesNotContain("TopHotZone", codeText, StringComparison.Ordinal);
        Assert.DoesNotContain("HotZoneHint", codeText, StringComparison.Ordinal);

        var addressBox = doc.Descendants(ns + "AutoSuggestBox")
            .Single(el => (string?)el.Attribute(x + "Name") == "AddressBox");
        Assert.Equal("1", (string?)addressBox.Attribute("Grid.Row"));
    }

    [Fact]
    public void Hamburger_opens_browser_toolbar_before_project_menu_in_browser_and_preserves_other_click_actions()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var windowXaml = XDocument.Load(Path.Combine(appDir, "InspirationWindow.xaml"));
        var windowCode = File.ReadAllText(Path.Combine(appDir, "InspirationWindow.xaml.cs"));
        var tabStripCode = File.ReadAllText(Path.Combine(appDir, "InspirationWindow.TabStrip.cs"));
        var browserCode = File.ReadAllText(Path.Combine(appDir, "SidebarBrowserPage.xaml.cs"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var hamburger = windowXaml.Descendants()
            .Single(el => (string?)el.Attribute(x + "Name") == "PageNavigationButton");
        Assert.Equal("ProjectMenuButton_PointerEntered", (string?)hamburger.Attribute("PointerEntered"));
        Assert.Equal("PageNavigationButton_PointerMoved", (string?)hamburger.Attribute("PointerMoved"));
        Assert.Equal("ProjectMenuButton_PointerExited", (string?)hamburger.Attribute("PointerExited"));
        Assert.Equal("ProjectMenuButton_PointerExited", (string?)hamburger.Attribute("PointerCanceled"));
        Assert.Null(hamburger.Attribute("PointerCaptureLost"));

        Assert.Contains("SidebarHeaderState.ResolveHamburgerHoverBehavior", windowCode, StringComparison.Ordinal);
        Assert.Contains("BrowserPageContent.NotifyHamburgerPointerEntered();", windowCode, StringComparison.Ordinal);
        Assert.Contains("BrowserPageContent.NotifyHamburgerPointerExited();", windowCode, StringComparison.Ordinal);

        var clickSection = ExtractSection(
            windowCode,
            "private void PageNavigationButton_Click(",
            "private async Task OpenProjectPickerFromPageAsync(");
        var browserBranch = clickSection.IndexOf("if (_selectedTab == SidebarTab.Browser)", StringComparison.Ordinal);
        var toolbarReveal = clickSection.IndexOf("BrowserPageContent.ToggleToolbarFromHeader();", StringComparison.Ordinal);
        var projectMenu = clickSection.IndexOf("ShowProjectPicker()", StringComparison.Ordinal);
        Assert.True(browserBranch >= 0 && toolbarReveal > browserBranch && projectMenu > toolbarReveal);
        Assert.Contains("return;", clickSection[toolbarReveal..projectMenu], StringComparison.Ordinal);
        Assert.Contains("NavigateToPrimaryPageAsync()", clickSection, StringComparison.Ordinal);
        Assert.Contains("CancelMergeSelection()", clickSection, StringComparison.Ordinal);
        Assert.Contains("ShowProjectPicker()", clickSection, StringComparison.Ordinal);
        Assert.Contains("HideProjectPicker()", clickSection, StringComparison.Ordinal);

        Assert.Contains("SidebarBrowserRevealToolbarMenuItem", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserTabRevealToolbarMenuItem", tabStripCode, StringComparison.Ordinal);
        Assert.Contains("BrowserPageContent.RevealToolbarForInput();", tabStripCode, StringComparison.Ordinal);
        Assert.Contains("AddKeyboardAccelerator(VirtualKey.L, FocusAddressBox);", browserCode, StringComparison.Ordinal);
        Assert.Contains("AddKeyboardAccelerator(VirtualKey.F, OpenFindBar);", browserCode, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Escape", browserCode, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(-10.0, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(200.0, false)]
    [InlineData(267.9, false)]
    [InlineData(SidebarBrowserToolbarState.InlineZoomLabelMinimumRowWidthDip, true)]
    [InlineData(308.0, true)]
    [InlineData(320.0, true)]
    [InlineData(504.0, true)]
    public void Inline_zoom_label_visibility_hides_label_when_toolbar_row_is_narrow(double widthDip, bool expectedVisible)
        => Assert.Equal(expectedVisible, SidebarBrowserToolbarState.ShouldShowInlineZoomLabel(widthDip));

    [Fact]
    public void Browser_toolbar_inlines_equal_width_zoom_buttons_without_a_zoom_dropdown()
    {
        var repoRoot = FindRepositoryRoot();
        var browserCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));

        Assert.DoesNotContain("AddBrowserActionMenu(\"页面缩放\"", browserCode, StringComparison.Ordinal);

        var initSection = ExtractSection(
            browserCode,
            "private void InitializeFlyouts()",
            "private void AddKeyboardAccelerator(");
        var openExternalIndex = initSection.IndexOf("AddBrowserAction(\"在默认浏览器打开\"", StringComparison.Ordinal);
        var zoomCallIndex = initSection.IndexOf("AddBrowserZoomActions();", StringComparison.Ordinal);
        var viewModeCallIndex = initSection.IndexOf("AddBrowserViewActions();", StringComparison.Ordinal);
        Assert.True(openExternalIndex >= 0 && zoomCallIndex > openExternalIndex && viewModeCallIndex > zoomCallIndex);

        Assert.Contains("AddBrowserAction(\"新建标签页\"", initSection, StringComparison.Ordinal);
        Assert.Contains("AddBrowserAction(\"将当前页设为默认主页\"", initSection, StringComparison.Ordinal);
        Assert.Contains("AddBrowserAction(\"默认页设置…\"", initSection, StringComparison.Ordinal);
        Assert.Contains("AddBrowserAction(\"复制当前网址\"", initSection, StringComparison.Ordinal);
        Assert.Contains("AddBrowserAction(\"查找网页内容…\"", initSection, StringComparison.Ordinal);
        Assert.Contains("AddBrowserAction(\"清除当前站点 Cookie 与缓存…\"", initSection, StringComparison.Ordinal);
        Assert.Contains("AddBrowserAction(\"打开开发者工具\"", initSection, StringComparison.Ordinal);
        Assert.Contains("AddProgressCheckActions();", initSection, StringComparison.Ordinal);

        var zoomSection = ExtractSection(
            browserCode,
            "private void AddBrowserZoomActions()",
            "private void AddBrowserViewActions()");
        Assert.Contains("new Button", zoomSection, StringComparison.Ordinal);
        Assert.DoesNotContain("DropDownButton", zoomSection, StringComparison.Ordinal);
        Assert.DoesNotContain("MenuFlyoutItem", zoomSection, StringComparison.Ordinal);

        var zoomOutIndex = zoomSection.IndexOf("\"缩小\"", StringComparison.Ordinal);
        var zoomResetIndex = zoomSection.IndexOf("\"100%\"", StringComparison.Ordinal);
        var zoomInIndex = zoomSection.IndexOf("\"放大\"", StringComparison.Ordinal);
        Assert.True(zoomOutIndex >= 0 && zoomResetIndex > zoomOutIndex && zoomInIndex > zoomResetIndex);

        var zoomOutCall = zoomSection[zoomOutIndex..zoomResetIndex];
        var zoomResetCall = zoomSection[zoomResetIndex..zoomInIndex];
        var zoomInCall = zoomSection[zoomInIndex..];
        Assert.Contains("ChangeZoom(-0.1)", zoomOutCall, StringComparison.Ordinal);
        Assert.Contains("ResetZoom()", zoomResetCall, StringComparison.Ordinal);
        Assert.Contains("ChangeZoom(0.1)", zoomInCall, StringComparison.Ordinal);

        Assert.Contains("SidebarBrowserZoomRow", zoomSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserZoomOutButton", zoomSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserZoomResetButton", zoomSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserZoomInButton", zoomSection, StringComparison.Ordinal);
        Assert.Contains("\"页面缩放\"", zoomSection, StringComparison.Ordinal);
        Assert.Contains("\"页面缩放：缩小\"", zoomSection, StringComparison.Ordinal);
        Assert.Contains("\"页面缩放：100%\"", zoomSection, StringComparison.Ordinal);
        Assert.Contains("\"页面缩放：放大\"", zoomSection, StringComparison.Ordinal);

        Assert.Contains("for (var i = 0; i < 3; i++)", zoomSection, StringComparison.Ordinal);
        Assert.Contains("buttonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });", zoomSection, StringComparison.Ordinal);
        Assert.Contains("MinWidth = 0", zoomSection, StringComparison.Ordinal);
        Assert.Contains("IsTabStop = true", zoomSection, StringComparison.Ordinal);
        Assert.Contains("HorizontalAlignment = HorizontalAlignment.Stretch", zoomSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserToolbarState.ShouldShowInlineZoomLabel", zoomSection, StringComparison.Ordinal);

        Assert.Contains("private void ChangeZoom(double delta)", browserCode, StringComparison.Ordinal);
        Assert.Contains("private void SetZoom(double zoom, bool saveDomain)", browserCode, StringComparison.Ordinal);
        Assert.Contains("private void ResetZoom()", browserCode, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserSettings.MinimumZoomFactor", browserCode, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserSettings.MaximumZoomFactor", browserCode, StringComparison.Ordinal);
        Assert.Contains("_settings.DomainZoomFactors", browserCode, StringComparison.Ordinal);
        Assert.Contains("_settings.DefaultZoomFactor", browserCode, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(-10.0, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(200.0, false)]
    [InlineData(267.9, false)]
    [InlineData(SidebarBrowserToolbarState.InlineViewModeLabelMinimumRowWidthDip, true)]
    [InlineData(308.0, true)]
    [InlineData(320.0, true)]
    [InlineData(504.0, true)]
    public void Inline_view_mode_label_visibility_hides_label_when_toolbar_row_is_narrow(double widthDip, bool expectedVisible)
        => Assert.Equal(expectedVisible, SidebarBrowserToolbarState.ShouldShowInlineViewModeLabel(widthDip));

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public void View_mode_checked_state_and_change_guard_keep_exactly_one_mode_active(
        bool useMobileUserAgent,
        bool expectedDesktopChecked,
        bool expectedMobileChecked)
    {
        var state = SidebarBrowserToolbarState.GetViewModeCheckedStates(useMobileUserAgent);

        Assert.Equal(expectedDesktopChecked, state.IsDesktopChecked);
        Assert.Equal(expectedMobileChecked, state.IsMobileChecked);
        Assert.False(SidebarBrowserToolbarState.ShouldApplyUserAgentChange(useMobileUserAgent, useMobileUserAgent));
        Assert.True(SidebarBrowserToolbarState.ShouldApplyUserAgentChange(useMobileUserAgent, !useMobileUserAgent));
    }

    [Fact]
    public void Resolve_user_agent_restores_captured_default_for_desktop_and_uses_mobile_override_for_mobile()
    {
        const string mobileUa = "Mozilla/5.0 (Linux; Android 14; Pixel 8 Pro) Mobile";
        const string capturedDefault = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Edge/159.0.0.0";

        Assert.Equal(mobileUa, SidebarBrowserToolbarState.ResolveUserAgentToApply(true, mobileUa, capturedDefault));
        Assert.Equal(capturedDefault, SidebarBrowserToolbarState.ResolveUserAgentToApply(false, mobileUa, capturedDefault));
        Assert.Null(SidebarBrowserToolbarState.ResolveUserAgentToApply(false, mobileUa, null));
        Assert.Null(SidebarBrowserToolbarState.ResolveUserAgentToApply(false, mobileUa, string.Empty));
        Assert.Null(SidebarBrowserToolbarState.ResolveUserAgentToApply(false, mobileUa, "   "));
    }

    [Fact]
    public void Browser_toolbar_inlines_side_by_side_view_mode_toggle_buttons_without_a_view_dropdown()
    {
        var repoRoot = FindRepositoryRoot();
        var browserCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var settingsCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserSettings.cs"));

        Assert.DoesNotContain("AddBrowserActionMenu(\"网页视图\"", browserCode, StringComparison.Ordinal);
        Assert.DoesNotContain("DesktopUserAgent = \"\"", browserCode, StringComparison.Ordinal);
        Assert.DoesNotContain("DefaultDesktopUserAgent", settingsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("DesktopUserAgent", settingsCode, StringComparison.Ordinal);

        var initSection = ExtractSection(
            browserCode,
            "private void InitializeFlyouts()",
            "private void AddKeyboardAccelerator(");
        var zoomCallIndex = initSection.IndexOf("AddBrowserZoomActions();", StringComparison.Ordinal);
        var viewModeCallIndex = initSection.IndexOf("AddBrowserViewActions();", StringComparison.Ordinal);
        var findCallIndex = initSection.IndexOf("AddBrowserAction(\"查找网页内容…\"", StringComparison.Ordinal);
        Assert.True(zoomCallIndex >= 0 && viewModeCallIndex > zoomCallIndex && findCallIndex > viewModeCallIndex);

        var viewSection = ExtractSection(
            browserCode,
            "private void AddBrowserViewActions()",
            "private static MenuFlyoutItem CreateMenuItem(");
        Assert.Contains("new ToggleButton", viewSection, StringComparison.Ordinal);
        Assert.DoesNotContain("DropDownButton", viewSection, StringComparison.Ordinal);
        Assert.DoesNotContain("MenuFlyoutItem", viewSection, StringComparison.Ordinal);

        var desktopIndex = viewSection.IndexOf("\"桌面版\"", StringComparison.Ordinal);
        var mobileIndex = viewSection.IndexOf("\"移动版\"", StringComparison.Ordinal);
        Assert.True(desktopIndex >= 0 && mobileIndex > desktopIndex);

        var desktopCall = viewSection[desktopIndex..mobileIndex];
        var mobileCall = viewSection[mobileIndex..];
        Assert.Contains("SetUserAgent(false)", desktopCall, StringComparison.Ordinal);
        Assert.Contains("SetUserAgent(true)", mobileCall, StringComparison.Ordinal);

        Assert.Contains("SidebarBrowserViewModeRow", viewSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserDesktopViewButton", viewSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserMobileViewButton", viewSection, StringComparison.Ordinal);
        Assert.Contains("\"网页视图\"", viewSection, StringComparison.Ordinal);
        Assert.Contains("\"网页视图：桌面版\"", viewSection, StringComparison.Ordinal);
        Assert.Contains("\"网页视图：移动版\"", viewSection, StringComparison.Ordinal);

        Assert.Contains("for (var i = 0; i < 2; i++)", viewSection, StringComparison.Ordinal);
        Assert.Contains("ColumnSpacing = 4", viewSection, StringComparison.Ordinal);
        Assert.Contains("buttonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });", viewSection, StringComparison.Ordinal);
        Assert.Contains("MinWidth = 0", viewSection, StringComparison.Ordinal);
        Assert.Contains("MinHeight = 32", viewSection, StringComparison.Ordinal);
        Assert.Contains("IsThreeState = false", viewSection, StringComparison.Ordinal);
        Assert.Contains("IsTabStop = true", viewSection, StringComparison.Ordinal);
        Assert.Contains("HorizontalAlignment = HorizontalAlignment.Stretch", viewSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserToolbarState.ShouldShowInlineViewModeLabel", viewSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserToolbarState.GetViewModeCheckedStates(_settings.UseMobileUserAgent)", viewSection, StringComparison.Ordinal);
        Assert.Contains("UpdateViewModeButtons();", viewSection, StringComparison.Ordinal);

        var loadSettingsSection = ExtractSection(
            browserCode,
            "private async Task LoadSettingsAsync()",
            "private void PersistSettings()");
        Assert.Contains("UpdateViewModeButtons();", loadSettingsSection, StringComparison.Ordinal);

        var setUserAgentSection = ExtractSection(
            browserCode,
            "private void SetUserAgent(bool mobile)",
            "private static string CreateMobileUserAgent(");
        Assert.Contains("SidebarBrowserToolbarState.ShouldApplyUserAgentChange(_settings.UseMobileUserAgent, mobile)", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("UpdateViewModeButtons();", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("_progressCheckCoordinator?.RequestStop(\"user_agent_changed\");", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("CreateMobileUserAgent", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserToolbarState.ResolveUserAgentToApply", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("GetCapturedDefaultUserAgent(webView)", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("if (targetUserAgent is not null) core.Settings.UserAgent = targetUserAgent;", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("core.Reload();", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("PersistSettings();", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("已切换到移动版网页视图并刷新页面。", setUserAgentSection, StringComparison.Ordinal);
        Assert.Contains("已切换到桌面版网页视图并刷新页面。", setUserAgentSection, StringComparison.Ordinal);

        var createWebViewSection = ExtractSection(
            browserCode,
            "private async Task CreateWebViewAsync(",
            "private Task<CoreWebView2Environment> GetEnvironmentAsync()");
        var captureIndex = createWebViewSection.IndexOf("CaptureDefaultUserAgent(webView, core);", StringComparison.Ordinal);
        var mobileApplyIndex = createWebViewSection.IndexOf("core.Settings.UserAgent = CreateMobileUserAgent(", StringComparison.Ordinal);
        Assert.True(captureIndex >= 0 && mobileApplyIndex > captureIndex);

        var releaseWebViewSection = ExtractSection(
            browserCode,
            "private void ReleaseWebView(WebView2 webView)",
            "private void InitializeFlyouts()");
        Assert.Contains("_webViewDefaultUserAgents.Remove(webView)", releaseWebViewSection, StringComparison.Ordinal);

        var sizeChangedSection = ExtractSection(
            browserCode,
            "private void BrowserLayer_SizeChanged(",
            "internal void Initialize(");
        Assert.Contains("UpdateZoomLabelVisibility", sizeChangedSection, StringComparison.Ordinal);
        Assert.Contains("UpdateViewModeLabelVisibility", sizeChangedSection, StringComparison.Ordinal);
    }

    [Fact]
    public void Browser_top_row_stretches_tabs_button_into_free_space_without_narrow_overflow()
    {
        var repoRoot = FindRepositoryRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml");
        var doc = XDocument.Load(xamlPath);
        var ns = doc.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var tabsButton = doc.Descendants(ns + "Button")
            .Single(el => (string?)el.Attribute(x + "Name") == "TabsButton");
        var topRow = tabsButton.Parent!;
        Assert.Equal("0", (string?)topRow.Attribute("Grid.Row"));
        Assert.Equal("*,Auto,Auto,Auto,Auto,Auto", (string?)topRow.Attribute("ColumnDefinitions"));
        Assert.Equal("4", (string?)topRow.Attribute("ColumnSpacing"));
        // Keep 8 DIP on each side: the outer 1 DIP is reserved for the
        // joined rim and is exchanged for border thickness in liquid glass.
        Assert.Equal("1,0,1,1", (string?)topRow.Parent!.Attribute("Padding"));
        Assert.Equal("7,8,7,0", (string?)topRow.Attribute("Margin"));

        Assert.True((string?)tabsButton.Attribute("Grid.Column") is null or "0");
        Assert.Equal("Stretch", (string?)tabsButton.Attribute("HorizontalAlignment"));
        Assert.Equal("Stretch", (string?)tabsButton.Attribute("HorizontalContentAlignment"));
        Assert.Equal("40", (string?)tabsButton.Attribute("MinWidth"));
        Assert.Equal("32", (string?)tabsButton.Attribute("Height"));
        Assert.Equal("8,0", (string?)tabsButton.Attribute("Padding"));
        Assert.Equal("TabsButton_PointerEntered", (string?)tabsButton.Attribute("PointerEntered"));
        Assert.Equal("TabsButton_PointerExited", (string?)tabsButton.Attribute("PointerExited"));

        var titleText = tabsButton.Descendants(ns + "TextBlock")
            .Single(el => (string?)el.Attribute(x + "Name") == "TabsButtonTitleText");
        Assert.Equal("CharacterEllipsis", (string?)titleText.Attribute("TextTrimming"));
        Assert.Equal("NoWrap", (string?)titleText.Attribute("TextWrapping"));

        var expectedCompactButtons = new[]
        {
            ("BackButton", "1"),
            ("ReloadButton", "2"),
            ("HomeButton", "3"),
            ("FavoriteButton", "4"),
            ("PinButton", "5")
        };
        var rowChildren = topRow.Elements().ToArray();
        Assert.Equal(6, rowChildren.Length);
        Assert.Same(tabsButton, rowChildren[0]);

        for (var index = 0; index < expectedCompactButtons.Length; index++)
        {
            var (name, column) = expectedCompactButtons[index];
            var button = rowChildren[index + 1];
            Assert.Equal(name, (string?)button.Attribute(x + "Name"));
            Assert.Equal(column, (string?)button.Attribute("Grid.Column"));
            Assert.Equal("32", (string?)button.Attribute("Width"));
            Assert.Equal("32", (string?)button.Attribute("Height"));
        }

        const double minimumTopRowWidthDip = 16.0 + 40.0 + (5 * 32.0) + (5 * 4.0);
        Assert.True(minimumTopRowWidthDip <= SidebarWindowLayout.MinimumWidthDip);
    }

    [Theory]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closed), true, false, true, nameof(SidebarBrowserToolbarTransitionAction.AnimateOpen))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closed), true, false, false, nameof(SidebarBrowserToolbarTransitionAction.ShowImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closed), false, false, true, nameof(SidebarBrowserToolbarTransitionAction.None))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closed), true, true, true, nameof(SidebarBrowserToolbarTransitionAction.None))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Opening), true, false, true, nameof(SidebarBrowserToolbarTransitionAction.None))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Opening), true, false, false, nameof(SidebarBrowserToolbarTransitionAction.ShowImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Opening), false, false, true, nameof(SidebarBrowserToolbarTransitionAction.AnimateClose))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Opening), false, false, false, nameof(SidebarBrowserToolbarTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Opening), true, true, true, nameof(SidebarBrowserToolbarTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Open), true, false, true, nameof(SidebarBrowserToolbarTransitionAction.None))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Open), true, false, false, nameof(SidebarBrowserToolbarTransitionAction.None))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Open), false, false, true, nameof(SidebarBrowserToolbarTransitionAction.AnimateClose))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Open), false, false, false, nameof(SidebarBrowserToolbarTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Open), true, true, true, nameof(SidebarBrowserToolbarTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closing), false, false, true, nameof(SidebarBrowserToolbarTransitionAction.None))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closing), false, false, false, nameof(SidebarBrowserToolbarTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closing), false, true, true, nameof(SidebarBrowserToolbarTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closing), true, true, true, nameof(SidebarBrowserToolbarTransitionAction.HideImmediate))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closing), true, false, true, nameof(SidebarBrowserToolbarTransitionAction.AnimateOpen))]
    [InlineData(nameof(SidebarBrowserToolbarVisualPhase.Closing), true, false, false, nameof(SidebarBrowserToolbarTransitionAction.ShowImmediate))]
    public void Toolbar_transition_action_handles_open_exit_rapid_reopen_reduced_motion_and_immediate_hide(
        string currentPhase,
        bool shouldBeOpen,
        bool hideImmediately,
        bool animationsEnabled,
        string expectedAction)
        => Assert.Equal(
            Enum.Parse<SidebarBrowserToolbarTransitionAction>(expectedAction),
            SidebarBrowserToolbarState.ResolveTransitionAction(
                Enum.Parse<SidebarBrowserToolbarVisualPhase>(currentPhase),
                shouldBeOpen,
                hideImmediately,
                animationsEnabled));

    [Fact]
    public void Attached_toolbar_motion_and_logical_phase_leave_time_for_exit_guard()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(210), SidebarTopSlide.EntranceDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(170), SidebarTopSlide.ExitDuration);
        Assert.True(SidebarBrowserToolbarState.ExitGuardMargin > TimeSpan.Zero);
        Assert.False(SidebarBrowserToolbarState.IsLogicallyOpen(SidebarBrowserToolbarVisualPhase.Closed));
        Assert.True(SidebarBrowserToolbarState.IsLogicallyOpen(SidebarBrowserToolbarVisualPhase.Opening));
        Assert.True(SidebarBrowserToolbarState.IsLogicallyOpen(SidebarBrowserToolbarVisualPhase.Open));
        Assert.False(SidebarBrowserToolbarState.IsLogicallyOpen(SidebarBrowserToolbarVisualPhase.Closing));
    }

    [Fact]
    public void Toolbar_animation_wiring_resets_cleanly_on_exit_reopen_modal_pane_switch_and_shutdown()
    {
        var repoRoot = FindRepositoryRoot();
        var browserCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var progressBridge = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.ProgressChecks.cs"));

        var shutdownSection = ExtractSection(
            browserCode,
            "internal void Shutdown()",
            "private void ReleaseWebView(WebView2 webView)");
        Assert.Contains("_toolbarExitGuardTimer.Stop();", shutdownSection, StringComparison.Ordinal);
        Assert.Contains("HideToolbarImmediate();", shutdownSection, StringComparison.Ordinal);

        var applySection = ExtractSection(
            browserCode,
            "private void ApplyToolbarVisibility(bool isExpanded)",
            "private bool AreSystemAnimationsEnabled()");
        Assert.Contains("var hideImmediately = _closed || !_isPaneActive || _pendingBrowserDialogs > 0 ||", applySection, StringComparison.Ordinal);
        Assert.Contains("BrowserLayer.ActualWidth <= 0 || BrowserLayer.ActualHeight <= 0;", applySection, StringComparison.Ordinal);
        Assert.Contains("SidebarBrowserToolbarState.ResolveTransitionAction(", applySection, StringComparison.Ordinal);
        Assert.Contains("AreSystemAnimationsEnabled()", applySection, StringComparison.Ordinal);
        Assert.Contains("StartToolbarEntranceAnimation(previousPhase);", applySection, StringComparison.Ordinal);
        Assert.Contains("StartToolbarExitAnimation();", applySection, StringComparison.Ordinal);
        Assert.Contains("ShowToolbarImmediate();", applySection, StringComparison.Ordinal);
        Assert.Contains("HideToolbarImmediate();", applySection, StringComparison.Ordinal);

        var entranceSection = ExtractSection(
            browserCode,
            "private void StartToolbarEntranceAnimation(",
            "private void StartToolbarExitAnimation()");
        Assert.Contains("SidebarTopSlide.Resolve(TopBarContainer.DesiredSize.Height", entranceSection, StringComparison.Ordinal);
        Assert.True(
            entranceSection.IndexOf("TopBarOverlayTransform.Y", StringComparison.Ordinal) <
            entranceSection.IndexOf("StopToolbarAnimation()", StringComparison.Ordinal));
        Assert.Contains("TopBarContainer.IsHitTestVisible = true;", entranceSection, StringComparison.Ordinal);

        var exitSection = ExtractSection(
            browserCode,
            "private void StartToolbarExitAnimation()",
            "private void StartToolbarStoryboard(");
        Assert.Contains("SidebarTopSlide.Resolve(TopBarContainer.ActualHeight", exitSection, StringComparison.Ordinal);
        Assert.True(
            exitSection.IndexOf("TopBarOverlayTransform.Y", StringComparison.Ordinal) <
            exitSection.IndexOf("StopToolbarAnimation()", StringComparison.Ordinal));
        Assert.Contains("TopBarContainer.IsHitTestVisible = false;", exitSection, StringComparison.Ordinal);
        var clearInputIndex = exitSection.IndexOf("ClearClosingToolbarInputState();", StringComparison.Ordinal);
        var generationGuardIndex = exitSection.IndexOf("generation != _toolbarAnimationGeneration", StringComparison.Ordinal);
        var phaseGuardIndex = exitSection.IndexOf("_toolbarVisualPhase != SidebarBrowserToolbarVisualPhase.Closing", StringComparison.Ordinal);
        var startStoryboardIndex = exitSection.IndexOf("StartToolbarStoryboard(", StringComparison.Ordinal);
        Assert.True(
            clearInputIndex >= 0 &&
            generationGuardIndex > clearInputIndex &&
            phaseGuardIndex > generationGuardIndex &&
            startStoryboardIndex > phaseGuardIndex);
        Assert.Contains("opening: false", exitSection, StringComparison.Ordinal);
        Assert.Contains("SidebarTopSlide.ExitDuration", exitSection, StringComparison.Ordinal);

        var storyboardSection = ExtractSection(
            browserCode,
            "private void StartToolbarStoryboard(",
            "private void CompleteToolbarAnimation(");
        Assert.DoesNotContain("\"Opacity\"", storyboardSection, StringComparison.Ordinal);
        Assert.Contains("EnableDependentAnimation = true", storyboardSection, StringComparison.Ordinal);
        Assert.Contains("Storyboard.SetTarget(slide, TopBarOverlayTransform);", storyboardSection, StringComparison.Ordinal);
        Assert.Contains("Storyboard.SetTargetProperty(slide, \"Y\");", storyboardSection, StringComparison.Ordinal);
        Assert.Contains("new CubicEase", storyboardSection, StringComparison.Ordinal);
        Assert.Contains("_toolbarExitGuardTimer.Start();", storyboardSection, StringComparison.Ordinal);

        var completeSection = ExtractSection(
            browserCode,
            "private void CompleteToolbarAnimation(",
            "private void ToolbarExitGuardTimer_Tick(");
        Assert.Contains("generation != _toolbarAnimationGeneration", completeSection, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(sender, _toolbarAnimationStoryboard)", completeSection, StringComparison.Ordinal);

        var hideSection = ExtractSection(
            browserCode,
            "private void HideToolbarImmediate()",
            "private void ResetToolbarVisuals()");
        var popupHideIndex = hideSection.IndexOf("ToolbarPopup.IsOpen = false;", StringComparison.Ordinal);
        var resetVisualsIndex = hideSection.IndexOf("ResetToolbarVisuals();", StringComparison.Ordinal);
        var stopAnimIndex = hideSection.IndexOf("StopToolbarAnimation();", StringComparison.Ordinal);
        Assert.True(popupHideIndex >= 0 && resetVisualsIndex > popupHideIndex && stopAnimIndex > resetVisualsIndex);

        var toggleSection = ExtractSection(
            browserCode,
            "internal void ToggleToolbarFromHeader()",
            "private void DismissToolbarInput()");
        Assert.Contains("var expanded = !IsToolbarLogicallyOpen;", toggleSection, StringComparison.Ordinal);

        var pointerEnterSection = ExtractSection(
            browserCode,
            "private void TopBarOverlay_PointerEntered(",
            "private void TopBarOverlay_PointerExited(");
        Assert.Contains("if (!IsToolbarLogicallyOpen) return;", pointerEnterSection, StringComparison.Ordinal);

        var gotFocusSection = ExtractSection(
            browserCode,
            "private void AddressBox_GotFocus(",
            "private static bool IsDescendantOf(");
        Assert.Contains("if (!IsToolbarLogicallyOpen)", gotFocusSection, StringComparison.Ordinal);
        Assert.Contains("MoveFocusOutOfToolbar();", gotFocusSection, StringComparison.Ordinal);

        var escapeSection = ExtractSection(
            browserCode,
            "private void CollapseFromEscape()",
            "private void UpdateHomeButtonForProject()");
        Assert.Contains("if (IsToolbarLogicallyOpen)", escapeSection, StringComparison.Ordinal);

        // Progress-check snapshot must keep reading physical ToolbarPopup.IsOpen to fail closed until hidden.
        Assert.Contains("var toolbarPopupOpen = ToolbarPopup.IsOpen;", progressBridge, StringComparison.Ordinal);
        Assert.DoesNotContain("IsToolbarLogicallyOpen", progressBridge, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pointer_commands_release_toolbar_after_leave_even_when_winui_preserves_keyboard_focus(bool revealedByHeader)
    {
        var state = new SidebarBrowserToolbarState();
        var hovered = CreateToolbarSignals() with { IsPointerInToolbar = true };
        if (revealedByHeader) state.SetManualVisibility(true);
        state.OnKeyboardInteraction();
        Assert.True(state.Update(hovered with { IsAddressBoxFocused = state.ShouldRetainKeyboardFocus(true) }, TimeSpan.Zero));

        // ButtonBase routes the press even if a subsequent GotFocus is not raised.
        // Simulate focus remaining on Back (or any other command) after the click.
        state.OnPointerInteraction(releaseManualReveal: true);
        Assert.False(state.ShouldRetainKeyboardFocus(true));
        Assert.True(state.Update(hovered, TimeSpan.FromMilliseconds(100)));

        var outside = hovered with { IsPointerInToolbar = false, IsAddressBoxFocused = state.ShouldRetainKeyboardFocus(true) };
        var exit = TimeSpan.FromMilliseconds(150);
        Assert.True(state.Update(outside, exit));
        Assert.True(state.Update(outside, exit + SidebarBrowserToolbarState.DefaultCollapseDelay - TimeSpan.FromMilliseconds(1)));
        Assert.False(state.Update(outside, exit + SidebarBrowserToolbarState.DefaultCollapseDelay));
    }

    [Fact]
    public void Pointer_commands_preserve_intentional_toolbar_locks_and_new_keyboard_focus()
    {
        var state = new SidebarBrowserToolbarState();
        state.OnPointerInteraction(releaseManualReveal: true);
        var outside = CreateToolbarSignals();
        var now = TimeSpan.Zero;

        foreach (var required in new[]
        {
            outside with { IsPinned = true },
            outside with { HasActivePage = false },
            outside with { HasStatusBanner = true },
            outside with { IsAddressBoxFocused = true },
            outside with { IsFlyoutOpen = true },
            outside with { IsFindBarOpen = true }
        })
        {
            Assert.True(state.Update(required, now));
            now += TimeSpan.FromSeconds(1);
            Assert.True(state.Update(required, now));
            Assert.Null(state.GetRemainingCollapseDelay(now));
        }

        state.OnKeyboardInteraction();
        Assert.True(state.ShouldRetainKeyboardFocus(true));
        Assert.True(state.Update(outside with { IsAddressBoxFocused = state.ShouldRetainKeyboardFocus(true) }, now));
        Assert.True(state.Update(outside, now));
        Assert.False(state.Update(outside, now + SidebarBrowserToolbarState.DefaultCollapseDelay));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Real_key_restores_retention_on_same_focus_target_without_getting_focus(bool platformKeptKeyboardFocus)
    {
        var state = new SidebarBrowserToolbarState();
        state.OnPointerInteraction(releaseManualReveal: true);
        Assert.False(state.ShouldRetainKeyboardFocus(platformKeptKeyboardFocus));

        var outside = CreateToolbarSignals();
        Assert.True(state.Update(outside, TimeSpan.Zero));
        Assert.NotNull(state.GetRemainingCollapseDelay(TimeSpan.Zero));

        // The pressed button still has focus; Space/Enter did not raise GettingFocus.
        state.OnKeyboardInteraction();
        Assert.True(state.Update(outside with
        {
            IsAddressBoxFocused = state.ShouldRetainKeyboardFocus(platformKeptKeyboardFocus, receivedKeyboardInput: true)
        }, TimeSpan.FromSeconds(1)));
        Assert.Null(state.GetRemainingCollapseDelay(TimeSpan.FromSeconds(1)));
        Assert.False(state.ShouldRetainKeyboardFocus(isPlatformKeyboardFocus: false, receivedKeyboardInput: false));

        state.OnPointerInteraction(releaseManualReveal: true);
        Assert.False(state.ShouldRetainKeyboardFocus(platformKeptKeyboardFocus, receivedKeyboardInput: true));
    }

    [Theory]
    [InlineData("Tabs")]
    [InlineData("Address")]
    public void Keyboard_reveal_waits_for_interactive_popup_and_consumes_failed_focus_once(string focusTarget)
    {
        var target = Enum.Parse<SidebarBrowserToolbarFocusTarget>(focusTarget);
        var reveal = new SidebarBrowserToolbarKeyboardReveal();
        var state = new SidebarBrowserToolbarState();
        var outside = CreateToolbarSignals();
        reveal.Request(target);
        Assert.Equal(SidebarBrowserToolbarFocusTarget.None, reveal.TakeWhenInteractive(false));
        Assert.True(reveal.IsPending);
        Assert.True(state.Update(outside with { IsAddressBoxFocused = reveal.IsPending }, TimeSpan.Zero));

        Assert.Equal(target, reveal.TakeWhenInteractive(true));
        Assert.False(reveal.IsPending);
        Assert.Equal(SidebarBrowserToolbarFocusTarget.None, reveal.TakeWhenInteractive(true));
        var focusFailed = TimeSpan.FromSeconds(1);
        Assert.True(state.Update(outside, focusFailed));
        Assert.False(state.Update(outside, focusFailed + SidebarBrowserToolbarState.DefaultCollapseDelay));

        reveal.Request(target);
        reveal.Cancel();
        Assert.Equal(SidebarBrowserToolbarFocusTarget.None, reveal.TakeWhenInteractive(true));
        Assert.False(reveal.IsPending);
    }

    [Fact]
    public void Toolbar_reconciles_pointer_after_child_popup_closes_without_refocusing_the_button()
    {
        var state = new SidebarBrowserToolbarState();
        state.OnPointerInteraction(releaseManualReveal: true);
        var inside = CreateToolbarSignals() with { IsPointerInToolbar = true };
        var outside = inside with { IsPointerInToolbar = false, IsAddressBoxFocused = state.ShouldRetainKeyboardFocus(true) };
        var time = TimeSpan.FromSeconds(1);
        Assert.True(state.Update(outside with { IsFlyoutOpen = true }, TimeSpan.Zero));
        Assert.True(state.Update(outside with { IsFlyoutOpen = true }, time));
        Assert.Null(state.GetRemainingCollapseDelay(time));

        Assert.True(state.Update(inside, time));
        Assert.True(state.Update(inside, time + TimeSpan.FromSeconds(1)));
        Assert.Null(state.GetRemainingCollapseDelay(time + TimeSpan.FromSeconds(1)));

        time += TimeSpan.FromSeconds(2);
        Assert.True(state.Update(outside, time));
        Assert.False(state.Update(outside, time + SidebarBrowserToolbarState.DefaultCollapseDelay));
    }

    [Fact]
    public void Transient_tab_picker_polling_repairs_a_missed_pointer_exit_but_leaves_standard_menu_open()
    {
        var picker = new SidebarBrowserTabPickerController();
        Assert.Equal(SidebarBrowserTabPickerAction.OpenTransient, picker.OnButtonPointerEntered(isMousePointer: true));
        Assert.True(picker.NeedsPointerReconciliation);
        picker.OnListPointerEntered();

        // Both old flags can be true when WebView2 receives the next native mouse move.
        var outside = TimeSpan.FromSeconds(1);
        picker.ReconcilePointer(isOnButton: false, isInList: false, outside);
        Assert.False(picker.IsPointerOnButton);
        Assert.False(picker.IsPointerInList);
        Assert.True(picker.HasPendingClose);

        picker.ReconcilePointer(isOnButton: false, isInList: true, outside + TimeSpan.FromMilliseconds(100));
        Assert.False(picker.HasPendingClose);
        picker.ReconcilePointer(isOnButton: false, isInList: false, outside + TimeSpan.FromSeconds(1));
        Assert.False(picker.ShouldCloseOnTick(outside + TimeSpan.FromSeconds(1) + SidebarBrowserTabPickerController.CloseGraceDelay - TimeSpan.FromMilliseconds(1)));
        Assert.True(picker.ShouldCloseOnTick(outside + TimeSpan.FromSeconds(1) + SidebarBrowserTabPickerController.CloseGraceDelay));

        Assert.Equal(SidebarBrowserTabPickerAction.OpenStandard, picker.OnButtonInvoked());
        Assert.False(picker.NeedsPointerReconciliation);
        picker.ReconcilePointer(isOnButton: false, isInList: false, outside);
        Assert.False(picker.ShouldCloseOnTick(outside + TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Toolbar_button_and_child_popup_focus_wiring_is_shared()
    {
        var repoRoot = FindRepositoryRoot();
        var code = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        Assert.Contains("TopBarContainer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ToolbarInput_PointerPressed), handledEventsToo: true)", code, StringComparison.Ordinal);
        Assert.Contains("_tabsFlyoutRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ToolbarInput_PointerPressed), handledEventsToo: true)", code, StringComparison.Ordinal);
        Assert.Contains("HasKeyboardFocusWithin(TopBarContainer)", code, StringComparison.Ordinal);
        Assert.Contains("HasKeyboardFocusWithin(_tabsFlyoutRoot)", code, StringComparison.Ordinal);
        Assert.Contains("TopBarContainer.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(ToolbarInput_PreviewKeyDown), handledEventsToo: true)", code, StringComparison.Ordinal);
        Assert.Contains("_tabsFlyoutRoot.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(ToolbarInput_PreviewKeyDown), handledEventsToo: true)", code, StringComparison.Ordinal);
        var key = ExtractSection(code, "private void ToolbarInput_PreviewKeyDown(", "private bool HasKeyboardFocusWithin(");
        Assert.Contains("_toolbarState.OnKeyboardInteraction();", key, StringComparison.Ordinal);
        Assert.Contains("GetFocusWithin(scope)", key, StringComparison.Ordinal);
        var reveal = ExtractSection(code, "internal void RevealToolbarForInput(", "private void CancelToolbarKeyboardInput()");
        Assert.Contains("TakeWhenInteractive(!_toolbarEntrancePreparing && IsToolbarLogicallyOpen)", reveal, StringComparison.Ordinal);
        Assert.Contains("TabsButton.Focus(FocusState.Keyboard);", reveal, StringComparison.Ordinal);
        Assert.Contains("if (AddressBox.Focus(FocusState.Keyboard))", reveal, StringComparison.Ordinal);
        Assert.DoesNotContain("_addressBoxFocused = true;", reveal, StringComparison.Ordinal);
        var entrance = ExtractSection(code, "private void BeginToolbarEntrance(", "private void StartToolbarExitAnimation()");
        Assert.Contains("CompleteToolbarKeyboardReveal();", entrance, StringComparison.Ordinal);
        Assert.Contains("SyncToolbarPointerExit(reconcileOpenToolbar: true)", code, StringComparison.Ordinal);
        Assert.Contains("AddressBox.RegisterPropertyChangedCallback(AutoSuggestBox.IsSuggestionListOpenProperty", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Browser_tab_picker_formats_current_tab_title_and_keeps_list_open_across_pointer_transfer()
    {
        Assert.Equal(
            SidebarBrowserTabPickerController.QuickStartDisplayTitle,
            SidebarBrowserTabPickerController.FormatCollapsedTabTitle(null));
        Assert.Equal(
            SidebarBrowserTabPickerController.QuickStartDisplayTitle,
            SidebarBrowserTabPickerController.FormatCollapsedTabTitle(new SidebarBrowserTab("t1", "Quick Start", "")));
        Assert.Equal(
            "ChatGPT",
            SidebarBrowserTabPickerController.FormatCollapsedTabTitle(new SidebarBrowserTab("t1", "  ChatGPT  ", "https://chatgpt.com/")));

        var controller = new SidebarBrowserTabPickerController();
        Assert.Equal(SidebarBrowserTabPickerAction.OpenTransient, controller.OnButtonPointerEntered(isMousePointer: true));
        Assert.True(controller.IsOpen);
        Assert.True(controller.OpenedByHover);

        // Moving pointer from TabsButton across the gap into the flyout must NOT close it.
        controller.OnButtonPointerExited(TimeSpan.FromMilliseconds(100));
        Assert.True(controller.HasPendingClose);
        Assert.False(controller.ShouldCloseOnTick(TimeSpan.FromMilliseconds(200)));
        controller.OnListPointerEntered();
        Assert.False(controller.HasPendingClose);
        Assert.False(controller.ShouldCloseOnTick(TimeSpan.FromMilliseconds(1000)));

        // Leaving list closes after grace delay.
        controller.OnListPointerExited(TimeSpan.FromMilliseconds(1200));
        Assert.False(controller.ShouldCloseOnTick(TimeSpan.FromMilliseconds(1459)));
        Assert.True(controller.ShouldCloseOnTick(TimeSpan.FromMilliseconds(1460)));
        Assert.False(controller.IsOpen);

        // Click / keyboard invocation opens in standard mode and ignores hover-exit.
        Assert.Equal(SidebarBrowserTabPickerAction.OpenStandard, controller.OnButtonInvoked());
        Assert.True(controller.IsOpen);
        Assert.False(controller.OpenedByHover);
        controller.OnButtonPointerExited(TimeSpan.FromMilliseconds(2000));
        Assert.False(controller.HasPendingClose);
        Assert.False(controller.ShouldCloseOnTick(TimeSpan.FromMilliseconds(3000)));

        // Escape / external dismiss resets state cleanly.
        controller.OnExternalDismissed();
        Assert.False(controller.IsOpen);

        var repoRoot = FindRepositoryRoot();
        var browserCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var titleChangedSection = ExtractSection(
            browserCode,
            "private void OnTitleChanged(",
            "private void OnProcessFailed(");
        Assert.Contains("UpdateTabsButtonPresentation();", titleChangedSection, StringComparison.Ordinal);
        Assert.DoesNotContain("TabsButton.Content = $\"{_tabs.Tabs.Count}", browserCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Browser_zoom_state_tracks_step_sequence_clamping_shortcuts_and_cleans_up_dom_content_loaded()
    {
        Assert.Equal("90%", SidebarBrowserZoomState.FormatZoomPercent(0.9000000000000001));
        Assert.Equal("100%", SidebarBrowserZoomState.FormatZoomPercent(0.9 + 0.1));
        Assert.Equal("110%", SidebarBrowserZoomState.FormatZoomPercent(1.0 + 0.1));
        Assert.Equal("100%", SidebarBrowserZoomState.FormatZoomPercent(1.0));
        Assert.Equal("25%", SidebarBrowserZoomState.FormatZoomPercent(0.05));
        Assert.Equal("500%", SidebarBrowserZoomState.FormatZoomPercent(9.0));

        Assert.Equal("页面缩放：100%", SidebarBrowserZoomState.FormatZoomResetAccessibleName(1.0));
        Assert.Equal("页面缩放：90%，重置为 100%", SidebarBrowserZoomState.FormatZoomResetAccessibleName(0.9));
        Assert.Equal("页面缩放：110%，重置为 100%", SidebarBrowserZoomState.FormatZoomResetAccessibleName(1.1));

        Assert.Equal(SidebarBrowserZoomShortcutKind.ZoomIn, SidebarBrowserZoomState.ResolveShortcut(187, ctrl: true, alt: false));
        Assert.Equal(SidebarBrowserZoomShortcutKind.ZoomOut, SidebarBrowserZoomState.ResolveShortcut(189, ctrl: true, alt: false));
        Assert.Equal(SidebarBrowserZoomShortcutKind.Reset, SidebarBrowserZoomState.ResolveShortcut(48, ctrl: true, alt: false));
        Assert.Equal(SidebarBrowserZoomShortcutKind.None, SidebarBrowserZoomState.ResolveShortcut(48, ctrl: true, alt: true));

        var repoRoot = FindRepositoryRoot();
        var browserCode = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var createSection = ExtractSection(
            browserCode,
            "private async Task CreateWebViewAsync(",
            "private Task<CoreWebView2Environment> GetEnvironmentAsync()");
        Assert.Contains("core.DOMContentLoaded += domContentLoadedHandler;", createSection, StringComparison.Ordinal);
        Assert.Contains("core.DOMContentLoaded -= domContentLoadedHandler", createSection, StringComparison.Ordinal);
        Assert.Contains("_applyingZoom", browserCode, StringComparison.Ordinal);
        Assert.Contains("UpdateZoomResetButton(", browserCode, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(640.0, false, false, nameof(SidebarBrowserToolbarActionsMode.SingleColumn))]
    [InlineData(520.0, false, false, nameof(SidebarBrowserToolbarActionsMode.SingleColumn))]
    [InlineData(468.0, true, false, nameof(SidebarBrowserToolbarActionsMode.CompactTwoColumn))]
    [InlineData(392.0, false, false, nameof(SidebarBrowserToolbarActionsMode.CompactTwoColumn))]
    [InlineData(392.0, true, true, nameof(SidebarBrowserToolbarActionsMode.CompactTwoColumn))]
    public void Browser_toolbar_layout_switches_to_compact_grid_under_tight_heights(
        double heightDip,
        bool isFindBarVisible,
        bool isStopProgressVisible,
        string expectedMode)
    {
        Assert.Equal(
            Enum.Parse<SidebarBrowserToolbarActionsMode>(expectedMode),
            SidebarBrowserToolbarLayoutPolicy.ResolveActionsLayoutMode(heightDip, isFindBarVisible, isStopProgressVisible));
    }

    private static SidebarBrowserToolbarSignals CreateToolbarSignals()
        => new(
            IsPinned: false,
            HasActivePage: true,
            HasStatusBanner: false,
            IsPointerOnTrigger: false,
            IsPointerInToolbar: false,
            IsAddressBoxFocused: false,
            IsFlyoutOpen: false,
            IsFindBarOpen: false);

    private static string ExtractSection(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find section start: {startMarker}");
        var end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Could not find section end: {endMarker}");
        return source[start..end];
    }

    private static string FindRepositoryRoot()
    {
        foreach (var startPath in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (DirectoryInfo? directory = new(startPath); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx"))) return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
