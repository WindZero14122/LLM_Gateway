using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarFilesToolbarTests
{
    [Fact]
    public void Header_presentation_shows_root_preview_filename_once_without_duplicate_subtitle()
    {
        var rootFile = SidebarFilesHeaderState.ResolveHeader(
            isPreviewVisible: true,
            projectName: "Gateway",
            activeRootPath: @"C:\work\repo",
            previewFileName: "AGENTS.md",
            previewRelativePath: "AGENTS.md");
        Assert.Equal("AGENTS.md", rootFile.Title);
        Assert.Equal(string.Empty, rootFile.Subtitle);
        Assert.False(rootFile.ShowSubtitle);
        Assert.True(rootFile.ShowBackButton);

        var nestedFile = SidebarFilesHeaderState.ResolveHeader(
            isPreviewVisible: true,
            projectName: "Gateway",
            activeRootPath: @"C:\work\repo",
            previewFileName: "MainPage.xaml.cs",
            previewRelativePath: "src/LLMGateway.App/MainPage.xaml.cs");
        Assert.Equal("MainPage.xaml.cs", nestedFile.Title);
        Assert.Equal("src/LLMGateway.App", nestedFile.Subtitle);
        Assert.True(nestedFile.ShowSubtitle);
        Assert.True(nestedFile.ShowBackButton);

        var treeBound = SidebarFilesHeaderState.ResolveHeader(
            isPreviewVisible: false,
            projectName: "Gateway",
            activeRootPath: @"C:\work\repo",
            previewFileName: "AGENTS.md",
            previewRelativePath: "AGENTS.md");
        Assert.Equal("Gateway", treeBound.Title);
        Assert.Equal(@"C:\work\repo", treeBound.Subtitle);
        Assert.True(treeBound.ShowSubtitle);
        Assert.False(treeBound.ShowBackButton);

        var unbound = SidebarFilesHeaderState.ResolveHeader(
            isPreviewVisible: false,
            projectName: null,
            activeRootPath: null,
            previewFileName: null,
            previewRelativePath: null);
        Assert.Equal("未绑定项目", unbound.Title);
        Assert.True(unbound.ShowSubtitle);
        Assert.False(unbound.ShowBackButton);
    }

    [Fact]
    public void Preview_action_layout_compacts_secondary_actions_to_overflow_on_narrow_widths()
    {
        var narrow = SidebarFilesHeaderState.ResolvePreviewActionLayout(320.0, canCopyContent: true);
        Assert.True(narrow.InlineOpen);
        Assert.True(narrow.InlineReveal);
        Assert.False(narrow.InlineCopyPath);
        Assert.False(narrow.InlineCopyContent);
        Assert.True(narrow.ShowOverflowButton);

        var wide = SidebarFilesHeaderState.ResolvePreviewActionLayout(440.0, canCopyContent: true);
        Assert.True(wide.InlineOpen);
        Assert.True(wide.InlineReveal);
        Assert.True(wide.InlineCopyPath);
        Assert.True(wide.InlineCopyContent);
        Assert.False(wide.ShowOverflowButton);
    }

    [Fact]
    public void Files_toolbar_state_hides_by_default_dwells_on_hover_and_keeps_open_for_pointer_transfer_or_element_marker()
    {
        var state = new SidebarFilesToolbarState();
        var idle = new SidebarFilesToolbarSignals(false, false, false, false, false);
        Assert.False(state.Update(idle, TimeSpan.Zero));

        // Hover trigger waits for dwell delay before sliding down.
        var triggerHover = idle with { IsPointerOnTrigger = true };
        Assert.False(state.Update(triggerHover, TimeSpan.FromMilliseconds(100)));
        Assert.True(state.IsDwellPending);
        Assert.True(state.Update(triggerHover, TimeSpan.FromMilliseconds(300)));

        // Crossing gap from hamburger into toolbar cancels pending close.
        Assert.True(state.Update(idle, TimeSpan.FromMilliseconds(350)));
        Assert.True(state.Update(idle with { IsPointerInToolbar = true }, TimeSpan.FromMilliseconds(500)));

        // Element selection holds open toolbar until deactivated.
        Assert.True(state.Update(idle with { IsElementSelectionActive = true }, TimeSpan.FromMilliseconds(1000)));
        Assert.True(state.Update(idle, TimeSpan.FromMilliseconds(1010)));
        Assert.False(state.Update(idle, TimeSpan.FromMilliseconds(1310)));

        // Rapid reopen during closing phase picks live start frame.
        Assert.Equal(
            SidebarBrowserToolbarTransitionAction.AnimateOpen,
            SidebarFilesToolbarState.ResolveTransitionAction(
                SidebarBrowserToolbarVisualPhase.Closing,
                shouldBeOpen: true,
                hideImmediately: false,
                animationsEnabled: true));
        Assert.Equal(
            SidebarBrowserToolbarTransitionAction.ShowImmediate,
            SidebarFilesToolbarState.ResolveTransitionAction(
                SidebarBrowserToolbarVisualPhase.Closed,
                shouldBeOpen: true,
                hideImmediately: false,
                animationsEnabled: false));
    }

    [Fact]
    public void Files_toolbar_hover_and_leave_cycle_is_unaffected_by_mouse_clicks_and_resets_cleanly_on_back()
    {
        var state = new SidebarFilesToolbarState();
        var idle = new SidebarFilesToolbarSignals(false, false, false, false, false);
        var onTrigger = idle with { IsPointerOnTrigger = true };
        var inToolbar = idle with { IsPointerInToolbar = true };

        // Mouse click before dwell or while hover-open produces None (must neither open nor close).
        Assert.Equal(
            SidebarFilesHeaderClickAction.None,
            SidebarHeaderState.ResolveFilesHeaderClickAction(
                SidebarHeaderAction.ProjectMenu,
                SidebarHeaderActivationSource.Mouse));
        Assert.False(state.Update(onTrigger, TimeSpan.FromMilliseconds(50)));
        Assert.True(state.Update(onTrigger, TimeSpan.FromMilliseconds(260)));

        // Moving onto toolbar keeps it open without manual visibility override.
        Assert.True(state.Update(idle, TimeSpan.FromMilliseconds(300)));
        Assert.True(state.Update(inToolbar, TimeSpan.FromMilliseconds(400)));

        // Leaving toolbar closes after collapse delay; rapid hover reopens after dwell.
        Assert.True(state.Update(idle, TimeSpan.FromMilliseconds(450)));
        Assert.False(state.Update(idle, TimeSpan.FromMilliseconds(760)));
        Assert.False(state.Update(onTrigger, TimeSpan.FromMilliseconds(800)));
        Assert.True(state.Update(onTrigger, TimeSpan.FromMilliseconds(1020)));

        // Preview Back navigates back and resets expanded state cleanly.
        Assert.Equal(
            SidebarFilesHeaderClickAction.NavigateBack,
            SidebarHeaderState.ResolveFilesHeaderClickAction(
                SidebarHeaderAction.Back,
                SidebarHeaderActivationSource.Mouse));
        state.ResetManualVisibility();
        Assert.False(state.Update(idle, TimeSpan.FromMilliseconds(1050), collapseImmediately: true));
    }

    [Fact]
    public void Files_xaml_and_window_routing_use_single_contextual_toolbar_without_project_menu_fallback()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var filesXaml = File.ReadAllText(Path.Combine(appDir, "SidebarFilesPage.xaml"));
        var filesCode = File.ReadAllText(Path.Combine(appDir, "SidebarFilesPage.xaml.cs"));
        var windowCode = File.ReadAllText(Path.Combine(appDir, "InspirationWindow.xaml.cs"));
        var tabStripCode = File.ReadAllText(Path.Combine(appDir, "InspirationWindow.TabStrip.cs"));
        var browserCode = File.ReadAllText(Path.Combine(appDir, "SidebarBrowserPage.xaml.cs"));

        var doc = XDocument.Parse(filesXaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var names = doc.Descendants()
            .Select(el => (string?)el.Attribute(x + "Name"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("FilesToolbarContainer", names);
        Assert.Contains("FilesToolbarOverlay", names);
        var overlay = Assert.Single(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "FilesToolbarOverlay");
        Assert.Equal("0,0,12,12", (string?)overlay.Attribute("CornerRadius"));
        Assert.Null(overlay.Attribute("BorderThickness"));
        Assert.Null(overlay.Attribute("BorderBrush"));
        Assert.Contains("FilesPageContent.AlignToolbarWithHeader(TabHeaderSurface.Margin)", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarTopSlide.Resolve(FilesToolbarContainer.DesiredSize.Height", filesCode, StringComparison.Ordinal);
        Assert.Contains("SidebarTopSlide.Resolve(FilesToolbarContainer.ActualHeight", filesCode, StringComparison.Ordinal);
        Assert.DoesNotContain("FilesToolbarOverlay.Opacity", filesCode, StringComparison.Ordinal);
        Assert.Contains("ToolbarTitleText", names);
        Assert.Contains("ToolbarSubtitleText", names);
        Assert.Contains("PreviewBackButton", names);
        Assert.Contains("PreviewOverflowButton", names);
        Assert.Contains("SidebarFilesToolbar", filesXaml, StringComparison.Ordinal);

        // Old stacked headers must be gone.
        Assert.DoesNotContain("PreviewNameText", names);
        Assert.DoesNotContain("PreviewPathText", names);
        Assert.DoesNotContain("ProjectNameText", names);
        Assert.DoesNotContain("ProjectPathText", names);

        // ProjectPicker / ProjectMenu must never open from Files tab, and mouse clicks never toggle the toolbar.
        Assert.DoesNotContain("ProjectMenuRequested", filesCode, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectMenuRequested", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarFilesRevealToolbarMenuItem", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarFilesTabRevealToolbarMenuItem", tabStripCode, StringComparison.Ordinal);
        Assert.Contains("if (_selectedTab == SidebarTab.Files)\n            return;", windowCode.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("if (_selectedTab == SidebarTab.Files || HeaderAction != SidebarHeaderAction.ProjectMenu)", windowCode, StringComparison.Ordinal);
        Assert.Contains("SidebarHeaderState.ResolveFilesHeaderClickAction(HeaderAction, activationSource)", windowCode, StringComparison.Ordinal);
        Assert.Contains("case SidebarFilesHeaderClickAction.NavigateBack:", windowCode, StringComparison.Ordinal);
        Assert.Contains("FilesPageContent.DismissToolbarImmediate();", windowCode, StringComparison.Ordinal);
        Assert.Contains("case SidebarFilesHeaderClickAction.ToggleToolbar:", windowCode, StringComparison.Ordinal);
        Assert.Contains("FilesPageContent.ToggleToolbarFromHeader(", windowCode, StringComparison.Ordinal);
        Assert.Contains("PageNavigationButton.AddHandler(UIElement.PointerPressedEvent, _pageNavigationPointerPressedHandler, true);", windowCode, StringComparison.Ordinal);
        Assert.Contains("PageNavigationButton.AddHandler(UIElement.PointerReleasedEvent, _pageNavigationPointerReleasedHandler, true);", windowCode, StringComparison.Ordinal);
        Assert.Contains("PageNavigationButton.AddHandler(UIElement.PointerCanceledEvent, _pageNavigationPointerCanceledHandler, true);", windowCode, StringComparison.Ordinal);
        Assert.Contains("PageNavigationButton.AddHandler(UIElement.KeyDownEvent, _pageNavigationKeyDownHandler, true);", windowCode, StringComparison.Ordinal);
        Assert.Contains("PageNavigationButton.RemoveHandler(UIElement.PointerPressedEvent, _pageNavigationPointerPressedHandler);", windowCode, StringComparison.Ordinal);
        Assert.Contains("FilesPageContent.DismissToolbarFromKeyboard();", windowCode, StringComparison.Ordinal);
        Assert.Contains("FilesRootGrid.AddHandler(UIElement.PointerPressedEvent, _outsidePointerPressedHandler, true);", filesCode, StringComparison.Ordinal);
        Assert.Contains("if (_closed || !IsToolbarLogicallyOpen || _elementSelectionActive || _flyoutOpen)", filesCode, StringComparison.Ordinal);
        Assert.Contains("FilesPageContent.NotifyHamburgerPointerEntered();", windowCode, StringComparison.Ordinal);
        Assert.Contains("FilesPageContent.SetElementSelectionActive(isActive);", windowCode, StringComparison.Ordinal);

        // Zoom accelerators are wired on WebView2 too, and dead uncalled NotifyWebViewZoomFactorChanged is removed.
        Assert.Contains("AddZoomKeyboardAccelerators(webView);", browserCode, StringComparison.Ordinal);
        Assert.DoesNotContain("NotifyWebViewZoomFactorChanged", browserCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Files_status_toast_floats_bottom_right_with_material_surface_and_preserves_tree_layout()
    {
        var repoRoot = FindRepositoryRoot();
        var appDir = Path.Combine(repoRoot, "src", "LLMGateway.App");
        var filesXaml = File.ReadAllText(Path.Combine(appDir, "SidebarFilesPage.xaml"));
        var filesCode = File.ReadAllText(Path.Combine(appDir, "SidebarFilesPage.xaml.cs"));

        var doc = XDocument.Parse(filesXaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var toastSurface = Assert.Single(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "FilesStatusToastSurface");
        Assert.Equal("Right", (string?)toastSurface.Attribute("HorizontalAlignment"));
        Assert.Equal("Bottom", (string?)toastSurface.Attribute("VerticalAlignment"));
        var statusBar = Assert.Single(toastSurface.Descendants(), e => (string?)e.Attribute(x + "Name") == "StatusBar");
        Assert.Equal("Transparent", (string?)statusBar.Attribute("Background"));
        Assert.Contains("InfoBarWarningSeverityBackgroundBrush", filesXaml, StringComparison.Ordinal);
        Assert.Contains("TreeLoadingRing", filesXaml, StringComparison.Ordinal);

        Assert.Contains("MaterialSurface.Apply(FilesStatusToastSurface, state, floating: true);", filesCode, StringComparison.Ordinal);
        Assert.Contains("RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateActivation());", filesCode, StringComparison.Ordinal);
        Assert.Contains("AppendSnapshotEntriesAsync", filesCode, StringComparison.Ordinal);
        Assert.Contains("CaptureScrollOffset", filesCode, StringComparison.Ordinal);
        Assert.Contains("RestoreScrollOffset", filesCode, StringComparison.Ordinal);
        Assert.Contains("ListView.ItemContainerTransitions", filesXaml, StringComparison.Ordinal);
        Assert.Contains("ReplaceRangeIncremental", filesCode, StringComparison.Ordinal);
        Assert.Contains("ReconcileInPlace", filesCode, StringComparison.Ordinal);
        Assert.Contains("FileSystemWatcher", filesCode, StringComparison.Ordinal);
        Assert.Contains("StopDirectoryWatcher", filesCode, StringComparison.Ordinal);
        Assert.Contains("NotifyFilters.FileName | NotifyFilters.DirectoryName", filesCode, StringComparison.Ordinal);
        var refreshStart = filesCode.IndexOf("private async Task RefreshRootPreservingExpansionAsync", StringComparison.Ordinal);
        var refreshEnd = filesCode.IndexOf("private async Task AppendSnapshotEntriesAsync", refreshStart, StringComparison.Ordinal);
        Assert.True(refreshStart >= 0 && refreshEnd > refreshStart);
        Assert.DoesNotContain("ResetTree();", filesCode[refreshStart..refreshEnd], StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }
        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
