using LLMGateway.App;
using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class SidebarWindowLayoutTests
{
    [Fact]
    public void Missing_lock_state_deserializes_as_unlocked()
    {
        var bounds = SidebarWindowLayout.ParseBounds(
            "{\"X\":100,\"Y\":120,\"Width\":520,\"Height\":760}");

        Assert.NotNull(bounds);
        Assert.False(bounds.Locked);
        Assert.Equal(
            "{\"X\":100,\"Y\":120,\"Width\":520,\"Height\":760,\"Locked\":false}",
            SidebarWindowLayout.SerializeBounds(bounds));
    }

    [Fact]
    public void Legacy_bounds_keep_their_json_shape_and_new_state_round_trips()
    {
        const string legacyJson = "{\"X\":100,\"Y\":120,\"Width\":520,\"Height\":760,\"Locked\":false}";
        var legacy = SidebarWindowLayout.ParseBounds(legacyJson);

        Assert.NotNull(legacy);
        Assert.Null(legacy.DpiScale);
        Assert.False(legacy.IsMaximized);
        Assert.Equal(legacyJson, SidebarWindowLayout.SerializeBounds(legacy));

        var maximized = legacy with { DpiScale = 1.5, IsMaximized = true };
        var serialized = SidebarWindowLayout.SerializeBounds(maximized);
        var roundTripped = SidebarWindowLayout.ParseBounds(serialized);

        Assert.Contains("\"DpiScale\":1.5", serialized, StringComparison.Ordinal);
        Assert.Contains("\"IsMaximized\":true", serialized, StringComparison.Ordinal);
        Assert.Equal(1.5, roundTripped?.DpiScale);
        Assert.True(roundTripped?.IsMaximized);
    }

    [Fact]
    public void Lock_state_survives_resize_and_can_be_cleared()
    {
        var locked = new SidebarWindowBounds
        {
            X = 10,
            Y = 20,
            Width = 520,
            Height = 760,
            Locked = true
        };

        var resized = SidebarWindowLayout.ApplyResize(locked, 680, 820, markUnlocked: false);

        Assert.True(resized.Locked);
        Assert.Equal(680, resized.Width);
        Assert.Equal(820, resized.Height);
        Assert.False(SidebarWindowLayout.ApplyResize(resized, 680, 820).Locked);
        Assert.False(SidebarWindowLayout.SetLocked(resized, false).Locked);
    }

    [Fact]
    public void Lock_control_copy_is_fixed_and_accessible_when_checked()
    {
        Assert.Equal("锁定布局", SidebarWindowLayout.GetLockAutomationName(locked: false));
        Assert.Equal("锁定布局，已锁定；再次点击可解除", SidebarWindowLayout.GetLockAutomationName(locked: true));
        Assert.Equal("锁定侧边栏位置和尺寸", SidebarWindowLayout.GetLockToolTip(locked: false));
        Assert.Contains("已锁定", SidebarWindowLayout.GetLockToolTip(locked: true));
    }

    [Fact]
    public void Size_application_success_is_only_reported_for_a_live_unlocked_window()
    {
        Assert.True(SidebarWindowLayout.ReportsSizeApplied(SidebarResizeResult.Applied));
        Assert.False(SidebarWindowLayout.ReportsSizeApplied(SidebarResizeResult.Locked));
        Assert.False(SidebarWindowLayout.ReportsSizeApplied(SidebarResizeResult.PersistedWithoutLiveWindow));
    }

    [Theory]
    [InlineData(SidebarWindowGeometryGuard.WindowPosChanging)]
    public void Locked_layout_rejects_window_geometry_messages(int message)
    {
        Assert.True(SidebarWindowLayout.ShouldBlockGeometryMessage(locked: true, message));
        Assert.False(SidebarWindowLayout.ShouldBlockGeometryMessage(locked: false, message));
    }

    [Theory]
    [InlineData(SidebarWindowGeometryGuard.WindowPosChanged)]
    [InlineData(SidebarWindowGeometryGuard.Move)]
    [InlineData(SidebarWindowGeometryGuard.Size)]
    [InlineData(SidebarWindowGeometryGuard.SysCommand)]
    [InlineData(SidebarWindowGeometryGuard.SysCommandEnd)]
    [InlineData(0x0000)]
    [InlineData(0x0001)]
    [InlineData(0x0002)]
    [InlineData(0x0010)]
    [InlineData(0x0084)]
    public void Locked_layout_does_not_block_unrelated_messages(int message)
    {
        Assert.False(SidebarWindowLayout.ShouldBlockGeometryMessage(locked: true, message));
    }

    [Theory]
    [InlineData(0xF000)]
    [InlineData(0xF001)]
    [InlineData(0xF008)]
    [InlineData(0xF010)]
    [InlineData(0xF030)]
    [InlineData(0xF032)]
    public void Locked_layout_blocks_move_resize_and_maximize_commands(long command)
    {
        Assert.True(SidebarWindowLayout.ShouldBlockSystemCommand(locked: true, command));
        Assert.False(SidebarWindowLayout.ShouldBlockSystemCommand(locked: false, command));
    }

    [Theory]
    [InlineData(0xF020)]
    [InlineData(0xF120)]
    [InlineData(0xF060)]
    public void Locked_layout_allows_minimize_restore_and_close_commands(long command)
    {
        Assert.False(SidebarWindowLayout.ShouldBlockSystemCommand(locked: true, command));
    }

    [Fact]
    public void Locked_window_position_preserves_both_position_and_size()
    {
        var position = new SidebarWindowGeometryGuard.WindowPosition
        {
            X = 20,
            Y = 30,
            Width = 640,
            Height = 960
        };

        SidebarWindowGeometryGuard.PreserveWindowPosition(ref position);

        Assert.True((position.Flags & 0x0001) != 0);
        Assert.True((position.Flags & 0x0002) != 0);
        Assert.Equal(20, position.X);
        Assert.Equal(640, position.Width);
    }

    [Fact]
    public void Sidebar_project_menu_keeps_only_switching_controls_and_removes_management_actions()
    {
        var repoRoot = FindRepositoryRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml");
        Assert.True(File.Exists(xamlPath), $"File not found: {xamlPath}");

        var doc = XDocument.Load(xamlPath);
        var ns = doc.Root!.Name.Namespace;
        var xaml = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var picker = doc.Descendants(ns + "Grid")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "ProjectPickerPopup")
            .Descendants(ns + "Border")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "ProjectPickerBorder");
        var menuGrid = picker.Elements(ns + "Grid").Single();
        var topRow = menuGrid.Elements(ns + "Grid")
            .Single(element => (string?)element.Attribute("ColumnDefinitions") == "*,8,*");

        Assert.Equal("主窗口", (string?)topRow.Elements(ns + "Button").Single().Attribute("Content"));
        Assert.Equal("锁定布局", (string?)topRow.Elements(ns + "ToggleButton").Single().Attribute("Content"));

        var allButtonCopy = picker.Descendants(ns + "Button")
            .Select(button => (string?)button.Attribute("Content"))
            .OfType<string>()
            .ToList();
        var unboundButton = picker.Descendants(ns + "Button")
            .Single(button => (string?)button.Attribute(xaml + "Name") == "UnboundProjectButton");
        Assert.Contains(unboundButton.Descendants(ns + "TextBlock"), text => (string?)text.Attribute("Text") == "未绑定事项");
        Assert.Equal(3, unboundButton.Descendants(ns + "Ellipse").Count());
        Assert.DoesNotContain("添加项目", allButtonCopy);
        Assert.DoesNotContain("更换", allButtonCopy);
        Assert.DoesNotContain("绑定", allButtonCopy);
        Assert.DoesNotContain("删除", allButtonCopy);
        Assert.DoesNotContain("打开主窗口", allButtonCopy);
        Assert.DoesNotContain("＋ 添加项目", allButtonCopy);
        Assert.DoesNotContain("未绑定", allButtonCopy);

        var allAutomationIds = picker.Descendants()
            .Select(el => (string?)el.Attribute("AutomationProperties.AutomationId"))
            .OfType<string>()
            .ToList();
        Assert.DoesNotContain("SidebarAddProjectButton", allAutomationIds);
    }

    [Theory]
    [InlineData(44, 55.5)] // compact file toolbar
    [InlineData(44, 221)]  // project picker
    [InlineData(44, 470)]  // expanded browser toolbar
    [InlineData(43.2, 78.4)]
    public void Joined_rims_share_a_light_origin_and_equal_falloff_at_the_seam(double header, double panel)
    {
        var metrics = Assert.IsType<SidebarJoinMetrics>(SidebarJoinMetrics.Measure(header, panel, 0.8));
        Assert.Equal(-header, metrics.PanelOriginY * panel, 5);
        Assert.Equal(metrics.HeaderRadiusY * header, metrics.PanelRadiusY * panel, 5);
        Assert.Equal(1 / metrics.HeaderRadiusY, -metrics.PanelOriginY / metrics.PanelRadiusY, 5);
        Assert.Equal(1 / 0.8, (1 - metrics.PanelOriginY) / metrics.PanelRadiusY, 5);
    }

    [Theory]
    [InlineData(0, 44)]
    [InlineData(44, 0)]
    [InlineData(44, double.NaN)]
    [InlineData(double.PositiveInfinity, 44)]
    public void Joined_rim_waits_for_valid_measurements(double header, double panel)
        => Assert.Null(SidebarJoinMetrics.Measure(header, panel, 0.8));

    [Fact]
    public void Sidebar_custom_material_is_applied_to_navigation_overlays_and_page_cards()
    {
        var root = FindRepositoryRoot();
        var window = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "InspirationWindow.xaml.cs"));
        var browser = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var files = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarFilesPage.xaml.cs"));
        var inspiration = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "InspirationPage.xaml.cs"));
        var costs = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarCostPage.xaml.cs"));
        var quotaCard = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarCostQuotaCard.xaml.cs"));

        Assert.Contains("MaterialSurface.Apply(TabHeaderSurface, state, topLeftEdgeOnly: true)", window, StringComparison.Ordinal);
        var markup = XDocument.Load(Path.Combine(root, "src", "LLMGateway.App", "InspirationWindow.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var header = Assert.Single(markup.Descendants(), e => (string?)e.Attribute(xaml + "Name") == "TabHeaderSurface");
        Assert.Equal("{StaticResource SidebarHeaderInsets}", (string?)header.Attribute("Margin"));
        var insets = Assert.Single(markup.Descendants(), e => (string?)e.Attribute(xaml + "Key") == "SidebarHeaderInsets");
        Assert.Equal("6,0,6,0", insets.Value);
        var tabs = Assert.Single(header.Descendants(), e => (string?)e.Attribute(xaml + "Name") == "TabStripScrollViewer");
        Assert.Equal("Enabled", (string?)tabs.Attribute("HorizontalScrollMode"));
        Assert.Contains("MaterialSurface.Apply(ProjectPickerBorder, state, drawCardEdge: false)", window, StringComparison.Ordinal);
        Assert.Contains("TopBarOverlay, TopBarOverlay.XamlRoot, ApplyToolbarBackdrop", browser, StringComparison.Ordinal);
        var blur = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarBrowserPage.ToolbarBlur.cs"));
        Assert.Contains("_toolbarBlurAllowed = !highContrast && transparency", blur, StringComparison.Ordinal);
        Assert.Contains("core.CapturePreviewAsync", blur, StringComparison.Ordinal);
        Assert.Contains("ToolbarPopup.Closed += (_, _) => StopToolbarBlur()", blur, StringComparison.Ordinal);
        Assert.Contains("ToolbarBlurLayer.Background = null", blur, StringComparison.Ordinal);
        Assert.Contains("MaterialSurface.Apply(FilesToolbarOverlay, state, drawCardEdge: false)", files, StringComparison.Ordinal);
        Assert.Contains("MaterialSurface.Apply(ImageCopiedToast, state)", inspiration, StringComparison.Ordinal);
        Assert.Contains("MaterialSurface.Apply(border, _appearanceState, floating: false)", inspiration, StringComparison.Ordinal);
        Assert.Contains("card.ApplyAppearanceState(state)", costs, StringComparison.Ordinal);
        Assert.Contains("MaterialSurface.Apply(CodexConnectionCard, state, floating: false)", quotaCard, StringComparison.Ordinal);
        Assert.Contains("MaterialSurface.Apply(CodexQuotaProtectionCard, state, floating: false)", quotaCard, StringComparison.Ordinal);
    }

    [Fact]
    public void Browser_toolbar_prepares_backdrop_before_reveal_and_retains_it_until_closed()
    {
        var root = FindRepositoryRoot();
        var browser = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarBrowserPage.xaml.cs"));
        var blur = File.ReadAllText(Path.Combine(root, "src", "LLMGateway.App", "SidebarBrowserPage.ToolbarBlur.cs"));
        var entrance = browser[browser.IndexOf("    private void StartToolbarEntranceAnimation", StringComparison.Ordinal)..
            browser.IndexOf("    private void StartToolbarExitAnimation", StringComparison.Ordinal)];
        Assert.True(entrance.IndexOf("TopBarOverlay.Opacity = 0;", StringComparison.Ordinal) <
                    entrance.IndexOf("ToolbarPopup.IsOpen = true;", StringComparison.Ordinal));
        Assert.True(entrance.IndexOf("await WaitForToolbarBlurAsync(generation);", StringComparison.Ordinal) <
                    entrance.IndexOf("BeginToolbarEntrance(motion, generation);", entrance.IndexOf("await ", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.Contains("generation != _toolbarAnimationGeneration", entrance, StringComparison.Ordinal);
        Assert.Contains("Environment.TickCount64 < deadline", blur, StringComparison.Ordinal);

        var exit = browser[browser.IndexOf("    private void StartToolbarExitAnimation", StringComparison.Ordinal)..
            browser.IndexOf("    private void StartToolbarStoryboard", StringComparison.Ordinal)];
        Assert.Contains("_toolbarEntrancePreparing", exit, StringComparison.Ordinal);
        Assert.DoesNotContain("ClearToolbarBlur", exit, StringComparison.Ordinal);
        Assert.Contains("ToolbarPopup.Closed += (_, _) => StopToolbarBlur()", blur, StringComparison.Ordinal);
    }

    [Fact]
    public void Sidebar_is_revealed_only_after_saved_layout_is_restored()
    {
        var repoRoot = FindRepositoryRoot();
        var appSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "App.xaml.cs"));
        var windowSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml.cs"));

        Assert.Contains("await _inspirationWindow.RevealAsync();", appSource, StringComparison.Ordinal);
        Assert.Contains("await _initializationTask;", windowSource, StringComparison.Ordinal);
        Assert.Contains("DisplayArea.GetFromRect(", windowSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DisplayArea.GetFromWindowId(AppWindow.Id", windowSource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"X\":100,\"Y\":120,\"Width\":0,\"Height\":760}")]
    [InlineData("{\"X\":100,\"Y\":120,\"Width\":520,\"Height\":-1}")]
    public void Invalid_persisted_bounds_are_rejected(string json)
        => Assert.Null(SidebarWindowLayout.ParseBounds(json));

    [Theory]
    [InlineData(520, 760, 1, 520, 760)]
    [InlineData(319, 479, 1, 352, 480)]
    [InlineData(351, 479, 1, 352, 480)]
    [InlineData(4000, 3000, 1, 3840, 2160)]
    [InlineData(520, 760, 1.5, 780, 1140)]
    [InlineData(200, 200, 1.5, 528, 720)]
    public void DIP_dimensions_scale_and_apply_product_bounds(
        double widthDip,
        double heightDip,
        double scale,
        int expectedWidth,
        int expectedHeight)
    {
        Assert.Equal(
            (expectedWidth, expectedHeight),
            SidebarWindowLayout.ScaleAndClampSize(widthDip, heightDip, scale));
    }

    [Theory]
    [InlineData(520, 760, 0)]
    [InlineData(double.NaN, 760, 1)]
    [InlineData(520, double.PositiveInfinity, 1)]
    public void Invalid_scale_input_is_rejected(double widthDip, double heightDip, double scale)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => SidebarWindowLayout.ScaleAndClampSize(widthDip, heightDip, scale));

    [Theory]
    [InlineData(200, 200, 1920, 1080, 352, 480)]
    [InlineData(320, 480, 1920, 1080, 352, 480)]
    [InlineData(3000, 2000, 1920, 1080, 1920, 1080)]
    [InlineData(900, 700, 800, 600, 800, 600)]
    [InlineData(0, 0, 250, 300, 250, 300)]
    public void Persisted_pixel_size_is_clamped_to_the_current_work_area(
        int width,
        int height,
        int workWidth,
        int workHeight,
        int expectedWidth,
        int expectedHeight)
    {
        Assert.Equal(
            (expectedWidth, expectedHeight),
            SidebarWindowLayout.ClampSize(width, height, workWidth, workHeight));
    }

    [Theory]
    [InlineData(1.0, 352, 480)]
    [InlineData(1.5, 528, 720)]
    [InlineData(2.0, 704, 960)]
    public void Minimum_pixel_size_scales_with_target_dpi(double dpiScale, int expectedWidth, int expectedHeight)
    {
        Assert.Equal(
            (expectedWidth, expectedHeight),
            SidebarWindowLayout.ClampSize(1, 1, 2000, 1200, dpiScale));
    }

    [Fact]
    public void Default_minimum_width_is_exposed_separately_from_current_window_size()
    {
        Assert.Equal(352, SidebarWindowLayout.MinimumWidthDip);
        Assert.Equal(100, SidebarWindowLayout.MinimumAllowedWidthDip);
        Assert.Equal(62, SidebarTabStripLogic.FixedTabWidthDip);

        var repoRoot = FindRepositoryRoot();
        var windowSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml.cs"));
        var mainPageXaml = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml"));
        var mainPageSource = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        XNamespace ui = mainPageXaml.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        Assert.Contains("SidebarWindowLayout.MinimumWidthDip", windowSource, StringComparison.Ordinal);
        var widthBox = Assert.Single(mainPageXaml.Descendants(ui + "NumberBox"),
            box => (string?)box.Attribute(x + "Name") == "SidebarWidthBox");
        Assert.Equal("352", (string?)widthBox.Attribute("Minimum"));
        var minimumWidthBox = Assert.Single(mainPageXaml.Descendants(ui + "NumberBox"),
            box => (string?)box.Attribute(x + "Name") == "SidebarMinimumWidthBox");
        Assert.Equal("352", (string?)minimumWidthBox.Attribute("Value"));
        Assert.Equal("100", (string?)minimumWidthBox.Attribute("Minimum"));
        Assert.Equal("3840", (string?)minimumWidthBox.Attribute("Maximum"));
        Assert.Contains("SidebarWindowLayout.MinimumWidthDip", mainPageSource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 352)]
    [InlineData("invalid", 352)]
    [InlineData("99", 100)]
    [InlineData("100", 100)]
    [InlineData("120", 120)]
    [InlineData("640", 640)]
    [InlineData("9000", 3840)]
    public void Stored_minimum_width_is_independent_and_bounded(string? stored, int expected)
        => Assert.Equal(expected, SidebarWindowLayout.ParseMinimumWidth(stored));

    [Fact]
    public void Custom_minimum_applies_in_physical_pixels_to_presets_and_restored_bounds()
    {
        Assert.Equal(902, SidebarWindowLayout.GetMinimumWidthPixels(601, 1.5));
        Assert.Equal((902, 900), SidebarWindowLayout.ScaleAndClampSize(380, 600, 1.5, 601));
        Assert.Equal((1020, 900), SidebarWindowLayout.ScaleAndClampSize(680, 600, 1.5, 601));
        Assert.Equal((0, 0, 800, 760), SidebarWindowLayout.ClampBounds(
            200, 0, 520, 760, 0, 0, 800, 900, 1.5, minimumWidthDip: 601));
    }

    [Fact]
    public void Frame_insets_keep_edges_snapped_without_hiding_the_title_bar()
    {
        var left = SidebarWindowLayout.ClampBounds(
            x: -40,
            y: -20,
            width: 520,
            height: 760,
            workX: 0,
            workY: 0,
            workWidth: 1920,
            workHeight: 1080,
            dpiScale: 1.0,
            horizontalFrameInset: 7,
            bottomFrameInset: 7);
        var bottom = SidebarWindowLayout.ClampBounds(
            x: 100,
            y: 900,
            width: 520,
            height: 480,
            workX: 0,
            workY: 0,
            workWidth: 1920,
            workHeight: 1080,
            dpiScale: 1.0,
            horizontalFrameInset: 7,
            bottomFrameInset: 7);

        Assert.Equal(-7, left.X);
        Assert.Equal(0, left.Y);
        Assert.Equal(607, bottom.Y);
    }

    [Fact]
    public void Disconnected_display_bounds_are_clamped_onto_the_nearest_work_area()
    {
        var restored = SidebarWindowLayout.ClampBounds(
            x: 3200,
            y: 1400,
            width: 800,
            height: 900,
            workX: 0,
            workY: 0,
            workWidth: 1920,
            workHeight: 1080,
            dpiScale: 1.0,
            horizontalFrameInset: 7,
            bottomFrameInset: 7);

        Assert.Equal((1127, 187, 800, 900), restored);
    }

    [Fact]
    public void Live_bounds_are_captured_only_for_visible_restored_windows()
    {
        Assert.True(SidebarWindowLayout.ShouldCaptureLiveBounds(isVisible: true, isMinimized: false, isMaximized: false));
        Assert.False(SidebarWindowLayout.ShouldCaptureLiveBounds(isVisible: true, isMinimized: true, isMaximized: false));
        Assert.False(SidebarWindowLayout.ShouldCaptureLiveBounds(isVisible: true, isMinimized: false, isMaximized: true));
        Assert.False(SidebarWindowLayout.ShouldCaptureLiveBounds(isVisible: false, isMinimized: false, isMaximized: false));
    }

    [Fact]
    public void Persistence_snapshot_uses_live_geometry_only_for_visible_restored_state()
    {
        var committed = new SidebarWindowBounds
        {
            X = 40,
            Y = 50,
            Width = 520,
            Height = 760,
            Locked = false,
            DpiScale = 1.0
        };

        var restored = SidebarWindowLayout.ResolveSnapshotForPersistence(
            committed, true, false, false, 100, 120, 640, 800, 1.5, locked: true);
        var maximized = SidebarWindowLayout.ResolveSnapshotForPersistence(
            committed, true, false, true, 0, 0, 1920, 1080, 1.5, locked: true);
        var minimized = SidebarWindowLayout.ResolveSnapshotForPersistence(
            committed with { IsMaximized = true }, true, true, false, -32000, -32000, 0, 0, 2.0, locked: true);
        var hidden = SidebarWindowLayout.ResolveSnapshotForPersistence(
            committed with { IsMaximized = true }, false, false, false, -32000, -32000, 0, 0, 2.0, locked: true);

        Assert.Equal((100, 120, 640, 800), (restored.X, restored.Y, restored.Width, restored.Height));
        Assert.Equal(1.5, restored.DpiScale);
        Assert.False(restored.IsMaximized);
        Assert.True(restored.Locked);
        Assert.Equal((40, 50, 520, 760), (maximized.X, maximized.Y, maximized.Width, maximized.Height));
        Assert.True(maximized.IsMaximized);
        Assert.Equal(1.0, maximized.DpiScale);
        Assert.Equal((40, 50, 520, 760), (minimized.X, minimized.Y, minimized.Width, minimized.Height));
        Assert.True(minimized.IsMaximized);
        Assert.Equal((40, 50, 520, 760), (hidden.X, hidden.Y, hidden.Width, hidden.Height));
        Assert.True(hidden.IsMaximized);
        Assert.True(minimized.Locked);
        Assert.True(hidden.Locked);
    }

    [Fact]
    public void Maximized_snapshot_prefers_a_valid_normal_position_when_supplied()
    {
        var committed = new SidebarWindowBounds { X = 40, Y = 50, Width = 520, Height = 760 };
        var snapshot = SidebarWindowLayout.ResolveSnapshotForPersistence(
            committed,
            true,
            false,
            true,
            0,
            0,
            1920,
            1080,
            1.5,
            locked: false,
            normalBounds: (80, 90, 640, 800));

        Assert.Equal((80, 90, 640, 800), (snapshot.X, snapshot.Y, snapshot.Width, snapshot.Height));
        Assert.True(snapshot.IsMaximized);
    }

    [Theory]
    [InlineData(0, 1080)]
    [InlineData(1920, -1)]
    public void Invalid_work_area_is_rejected(int workWidth, int workHeight)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => SidebarWindowLayout.ClampSize(520, 760, workWidth, workHeight));

    [Fact]
    public void Normal_window_close_routes_through_gateway_shutdown_before_window_destruction()
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "App.xaml.cs");
        var source = File.ReadAllText(path);
        var closingStart = source.IndexOf("private void OnAppWindowClosing", StringComparison.Ordinal);
        var closedStart = source.IndexOf("private void OnWindowClosed", StringComparison.Ordinal);
        Assert.True(closingStart >= 0 && closedStart > closingStart);
        var closing = source[closingStart..closedStart];
        Assert.Contains("args.Cancel = true;", closing, StringComparison.Ordinal);
        Assert.Contains("if (HideToTray()) return;", closing, StringComparison.Ordinal);
        Assert.Contains("TryEnqueue(ExitApp)", closing, StringComparison.Ordinal);

        var exitStart = source.IndexOf("private void ExitApp()", StringComparison.Ordinal);
        var stop = source.IndexOf("await StopGatewayAsync();", exitStart, StringComparison.Ordinal);
        var close = source.IndexOf("_window?.Close();", exitStart, StringComparison.Ordinal);
        Assert.True(exitStart >= 0 && stop > exitStart && close > stop);
    }

    [Fact]
    public void Hiding_main_window_invalidates_usage_without_loading_the_providers_section()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var source = File.ReadAllText(Path.Combine(appRoot, "MainPage.xaml.cs"));
        var clearStart = source.IndexOf("private void ClearCodexModelUsage()", StringComparison.Ordinal);
        var clearEnd = source.IndexOf("private void CodexModelUsageRead_Click", StringComparison.Ordinal);
        Assert.True(clearStart >= 0 && clearEnd > clearStart);
        var clear = source[clearStart..clearEnd];
        var invalidate = clear.IndexOf("_codexModelUsageVersion++;", StringComparison.Ordinal);
        Assert.True(invalidate >= 0 && invalidate < clear.IndexOf("if (CodexModelUsageRows", StringComparison.Ordinal));
        Assert.Contains("if (CodexModelUsageRows is { } rows) rows.Children.Clear();", clear, StringComparison.Ordinal);
        Assert.Contains("if (CodexModelUsageSummaryGrid is { } summary) summary.Visibility = Visibility.Collapsed;", clear, StringComparison.Ordinal);
        Assert.Contains("if (CodexModelUsageStatus is { } status)", clear, StringComparison.Ordinal);
        Assert.Contains("status.Text = string.Empty;", clear, StringComparison.Ordinal);
        Assert.Contains("if (CodexModelUsageReadButton is { } button)", clear, StringComparison.Ordinal);
        Assert.Contains("button.IsEnabled = true;", clear, StringComparison.Ordinal);
        Assert.DoesNotContain("FindName(", clear, StringComparison.Ordinal);
    }

    [Fact]
    public void Main_window_does_not_hide_when_explorer_drops_the_tray_icon()
    {
        var appRoot = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var tray = File.ReadAllText(Path.Combine(appRoot, "TrayIcon.cs"));
        var app = File.ReadAllText(Path.Combine(appRoot, "App.xaml.cs"));
        Assert.Contains("RegisterWindowMessage(\"TaskbarCreated\")", tray, StringComparison.Ordinal);
        Assert.Contains("if (!TryRegisterIcon()) _onUnavailable();", tray, StringComparison.Ordinal);
        Assert.Contains("_trayIcon?.IsAvailable != true", app, StringComparison.Ordinal);
        Assert.Contains("onUnavailable: RestoreWindowIfTrayUnavailable", app, StringComparison.Ordinal);
        Assert.Contains("DestroyIcon(icon);", app, StringComparison.Ordinal);
    }

    [Fact]
    public void External_sidebar_launch_moves_to_the_home_header_without_becoming_a_navigation_destination()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var markup = XDocument.Load(Path.Combine(app, "MainPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace ui = markup.Root!.Name.Namespace;
        var navigation = Assert.Single(markup.Descendants(ui + "NavigationView.MenuItems"));
        Assert.DoesNotContain(navigation.Elements(ui + "NavigationViewItem"),
            item => (string?)item.Attribute("Tag") == "inspiration");

        var launcher = Assert.Single(markup.Descendants(ui + "Button"),
            button => (string?)button.Attribute(x + "Name") == "OpenExternalSidebarButton");
        Assert.Contains(launcher.Ancestors(), element => (string?)element.Attribute(x + "Name") == "HomeSection");
        var floatingBar = Assert.Single(markup.Descendants(ui + "Border"),
            border => (string?)border.Attribute(x + "Name") == "HomeFloatingActionBar");
        Assert.Contains(floatingBar, launcher.Ancestors());
        Assert.Equal("Right", (string?)floatingBar.Attribute("HorizontalAlignment"));
        Assert.Equal("Bottom", (string?)floatingBar.Attribute("VerticalAlignment"));
        Assert.DoesNotContain(launcher.AncestorsAndSelf().TakeWhile(e => e != floatingBar.Parent),
            element => element.Attribute("Translation") is not null);
        var caster = Assert.Single(floatingBar.ElementsBeforeSelf(ui + "Border"),
            border => (string?)border.Attribute(x + "Name") == "HomeFloatingActionShadow");
        Assert.Equal("False", (string?)caster.Attribute("IsHitTestVisible"));
        Assert.Empty(caster.Descendants(ui + "Button"));

        var primaryGroup = launcher.Parent!;
        Assert.Equal("HomePrimaryActionGroup", (string?)primaryGroup.Attribute(x + "Name"));
        var gatewaySwitch = Assert.Single(launcher.ElementsAfterSelf());
        Assert.Equal("GatewayStartStopButton", (string?)gatewaySwitch.Attribute(x + "Name"));
        Assert.Equal("OpenExternalSidebarButton", (string?)launcher.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("打开外置侧边栏", (string?)launcher.Attribute("AutomationProperties.Name"));
        Assert.Equal("打开外置侧边栏", (string?)launcher.Attribute("ToolTipService.ToolTip"));
        Assert.Null(launcher.Attribute("IsTabStop"));
        Assert.Equal("OpenExternalSidebarButton_Click", (string?)launcher.Attribute("Click"));
        Assert.Equal("56", (string?)launcher.Attribute("Height"));
        Assert.Equal((string?)gatewaySwitch.Attribute("Height"), (string?)launcher.Attribute("Height"));
        Assert.Equal("44", (string?)launcher.Attribute("MinWidth"));
        Assert.Equal("14,0", (string?)launcher.Attribute("Padding"));
        Assert.Equal("8", (string?)launcher.Attribute("CornerRadius"));
        Assert.Null(launcher.Attribute("Width"));

        var content = Assert.Single(launcher.Elements(ui + "StackPanel"));
        Assert.Equal("Horizontal", (string?)content.Attribute("Orientation"));
        Assert.Equal("8", (string?)content.Attribute("Spacing"));
        var icon = Assert.Single(content.Elements(ui + "FontIcon"));
        Assert.Equal("\uE90D", (string?)icon.Attribute("Glyph"));
        Assert.Equal("16", (string?)icon.Attribute("FontSize"));
        Assert.Equal("{ThemeResource SymbolThemeFontFamily}", (string?)icon.Attribute("FontFamily"));
        var label = Assert.Single(content.Elements(ui + "TextBlock"));
        Assert.Equal("侧边栏", (string?)label.Attribute("Text"));
        Assert.Empty(launcher.Descendants(ui + "SymbolIcon"));

        var actions = primaryGroup.Parent!;
        Assert.Equal("HomeHeaderActions", (string?)actions.Attribute(x + "Name"));
        Assert.Equal(floatingBar, actions.Parent);
        Assert.Single(actions.Elements());
        var keySection = Assert.Single(markup.Descendants(ui + "StackPanel"),
            element => (string?)element.Attribute(x + "Name") == "KeysSection");
        var access = Assert.Single(keySection.Elements(ui + "StackPanel"),
            element => (string?)element.Attribute(x + "Name") == "KeyAccessPanel");
        var endpointCard = Assert.Single(access.Elements(ui + "Border"),
            element => (string?)element.Attribute(x + "Name") == "KeyApiEndpointCard");
        Assert.Equal("MaterialCard_Loaded", (string?)endpointCard.Attribute("Loaded"));
        Assert.Equal("MaterialCard_Unloaded", (string?)endpointCard.Attribute("Unloaded"));
        Assert.Empty(access.Descendants(ui + "ListView"));
        Assert.Equal(new[] { "CopyApiBaseUrlButton_Click", "ChangeGatewayPortButton_Click" },
            endpointCard.Descendants(ui + "Button").Select(button => (string?)button.Attribute("Click")).ToArray());
        var homeSection = Assert.Single(markup.Descendants(ui + "Grid"),
            grid => (string?)grid.Attribute(x + "Name") == "HomeSection");
        Assert.Contains(homeSection.Elements(ui + "ScrollViewer"),
            scroller => (string?)scroller.Attribute(x + "Name") == "HomeScrollViewer");

        var source = File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs"));
        var toast = Assert.Single(homeSection.Elements(ui + "Border"),
            element => (string?)element.Attribute(x + "Name") == "GatewayStatusToastSurface");
        Assert.Equal("Bottom", (string?)toast.Attribute("VerticalAlignment"));
        Assert.Equal("Right", (string?)toast.Attribute("HorizontalAlignment"));
        Assert.Equal("GatewayInfoBar", (string?)Assert.Single(toast.Elements(ui + "InfoBar")).Attribute(x + "Name"));
        Assert.Contains("GatewayInfoBar.IsOpen", (string)toast.Attribute("Visibility")!, StringComparison.Ordinal);
        Assert.Contains("MaterialSurface.Apply(GatewayStatusToastSurface, state);", source, StringComparison.Ordinal);
        Assert.Contains("barBottomMargin + HomeFloatingActionBar.ActualHeight + 8", source, StringComparison.Ordinal);
        Assert.Contains("endpoint.Text = apiBaseUrl;", source, StringComparison.Ordinal);
        Assert.Contains("OpenExternalSidebarButton.Height = actionHeight;", source, StringComparison.Ordinal);
        Assert.Contains("GatewayStartStopButton.Height = actionHeight;", source, StringComparison.Ordinal);
        var handler = source.IndexOf("private void OpenExternalSidebarButton_Click(", StringComparison.Ordinal);
        var next = source.IndexOf("private void GatewayStartStopButton_Click(", StringComparison.Ordinal);
        Assert.True(handler >= 0 && next > handler);
        Assert.Contains("ShowInspirationWindow()", source[handler..next], StringComparison.Ordinal);
        Assert.Contains("=> OpenExternalSidebar();", source[handler..next], StringComparison.Ordinal);
        Assert.DoesNotContain("RootNavView.SelectedItem", source[handler..next], StringComparison.Ordinal);

        var mcpSource = File.ReadAllText(Path.Combine(app, "MainPage.McpManagement.cs"));
        Assert.DoesNotContain("NavItemInspiration", mcpSource, StringComparison.Ordinal);
        var mcpCase = mcpSource.IndexOf("case McpSettingsDestination.InspirationSidebar:", StringComparison.Ordinal);
        var endOfCase = mcpSource.IndexOf("break;", Math.Max(mcpCase, 0), StringComparison.Ordinal);
        Assert.True(mcpCase >= 0 && endOfCase > mcpCase);
        Assert.Contains("OpenExternalSidebar();", mcpSource[mcpCase..endOfCase], StringComparison.Ordinal);
    }

    [Fact]
    public void Drag_and_keyboard_accessible_menu_share_the_same_navigation_order_persistence()
    {
        var page = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        Assert.Contains("InitializeNavReorderMenus();", page, StringComparison.Ordinal);
        Assert.Contains("item.ContextFlyout = menu;", page, StringComparison.Ordinal);
        Assert.Contains("MoveNavItemAsync(item, RootNavView.MenuItems.IndexOf(item) - 1", page, StringComparison.Ordinal);
        Assert.Contains("MoveNavItemAsync(item, RootNavView.MenuItems.IndexOf(item) + 1", page, StringComparison.Ordinal);
        Assert.Contains("await MoveNavItemAsync(dragged, toIndex", page, StringComparison.Ordinal);
        Assert.Contains("await SaveNavOrderAsync();", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ProviderCard")]
    [InlineData("ProviderModelCard")]
    public void Provider_cards_use_theme_background_and_textual_state(string cardType)
    {
        var markup = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml"));
        var start = markup.IndexOf($"<DataTemplate x:DataType=\"local:{cardType}\">", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = markup.IndexOf("</DataTemplate>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var template = markup[start..end];
        Assert.Contains("Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\"", template, StringComparison.Ordinal);
        Assert.Contains("Text=\"{x:Bind StateText, Mode=OneWay}\"", template, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"{x:Bind StateControlName}\"", template, StringComparison.Ordinal);
        Assert.DoesNotContain("Background=\"{x:Bind CardBackground", template, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_port_keeps_dialog_open_and_reports_a_readable_message()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var start = source.IndexOf("private void ChangeGatewayPortButton_Click", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("private void GatewayStartStopButton_Click", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var dialog = source[start..end];
        Assert.Contains("ValidationMode = NumberBoxValidationMode.Disabled", dialog, StringComparison.Ordinal);
        Assert.Contains("parsed is >= 1 and <= 65_535", dialog, StringComparison.Ordinal);
        Assert.Contains("args.Cancel = true;", dialog, StringComparison.Ordinal);
        Assert.Contains("error.IsOpen = true;", dialog, StringComparison.Ordinal);
        Assert.Contains("AutomationLiveSetting.Assertive", dialog, StringComparison.Ordinal);
    }

    [Fact]
    public void Sidebar_recalculates_minimum_size_when_monitor_dpi_changes()
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "InspirationWindow.xaml.cs");
        var source = File.ReadAllText(path);
        Assert.Contains("_dpiRoot.Changed += OnSidebarXamlRootChanged;", source, StringComparison.Ordinal);
        Assert.Contains("_dpiRoot.Changed -= OnSidebarXamlRootChanged;", source, StringComparison.Ordinal);
        Assert.Contains("sender.RasterizationScale - _preferredMinimumScale", source, StringComparison.Ordinal);
    }

    [Fact]
    public void About_uses_the_active_data_directory_instead_of_a_fixed_legacy_path()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        Assert.Contains("Text=\"{x:Bind DataDirectorySummary}\"", File.ReadAllText(Path.Combine(app, "MainPage.xaml")), StringComparison.Ordinal);
        Assert.Contains("DataDirectorySummary => $\"数据目录：{_dataDirectories.DirectoryPath}\"", File.ReadAllText(Path.Combine(app, "MainPage.xaml.cs")), StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")) || Directory.Exists(Path.Combine(current, ".git")))
                return current;
            current = Directory.GetParent(current)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
