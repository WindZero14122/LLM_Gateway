using System.Xml.Linq;
using LLMGateway.App;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class SidebarTabStripTests
{
    [Fact]
    public void Hidden_tabs_default_visible_preserve_order_and_never_strand_selection()
    {
        Assert.Empty(SidebarTabStripLogic.ParseHidden(null));
        Assert.Empty(SidebarTabStripLogic.ParseHidden("unknown"));
        Assert.Empty(SidebarTabStripLogic.ParseHidden("inspiration,files,cost,browser,terminal,tasks,git"));
        var order = new[] { SidebarTab.Terminal, SidebarTab.Browser, SidebarTab.Inspiration, SidebarTab.Files, SidebarTab.Cost };
        var hidden = SidebarTabStripLogic.ParseHidden("browser, terminal,unknown");
        Assert.Equal(2, hidden.Count);
        Assert.Equal(SidebarTab.Inspiration, SidebarTabStripLogic.ResolveVisibleTab(order, hidden, SidebarTab.Browser));
        Assert.Equal(SidebarTab.Files, SidebarTabStripLogic.ResolveVisibleTab(order, hidden, SidebarTab.Files));
        Assert.Equal(SidebarTab.Terminal, SidebarTabStripLogic.ResolveVisibleTab(order, new HashSet<SidebarTab>(), SidebarTab.Terminal));
        Assert.Equal(SidebarTab.Terminal, order[0]);
        var moved = SidebarTabStripLogic.MoveVisibleAdjacent(order, SidebarTabStripLogic.ParseHidden("browser"), SidebarTab.Terminal, 1);
        Assert.Equal(new[] { SidebarTab.Inspiration, SidebarTab.Browser, SidebarTab.Terminal, SidebarTab.Files, SidebarTab.Cost, SidebarTab.Tasks, SidebarTab.Git }, moved);
        Assert.Null(SidebarTabStripLogic.MoveVisibleAdjacent(order, hidden, SidebarTab.Browser, 1));
    }

    [Fact]
    public void Slide_direction_follows_reordered_tabs_and_respects_reduced_motion()
    {
        var order = SidebarTabStripLogic.ParseOrder("browser|files|cost|terminal|inspiration");
        Assert.Equal(70, SidebarTabStripLogic.PageSlideOffset(order, SidebarTab.Browser, SidebarTab.Files, 350, true));
        Assert.Equal(-70, SidebarTabStripLogic.PageSlideOffset(order, SidebarTab.Files, SidebarTab.Browser, 350, true));
        Assert.Equal(0, SidebarTabStripLogic.PageSlideOffset(order, SidebarTab.Files, SidebarTab.Files, 350, true));
        Assert.Equal(0, SidebarTabStripLogic.PageSlideOffset(order, SidebarTab.Files, SidebarTab.Browser, 350, false));
        Assert.Equal(0, SidebarTabStripLogic.PageSlideOffset(order, SidebarTab.Files, SidebarTab.Browser, 0, true));
        Assert.Equal(96, SidebarTabStripLogic.PageSlideOffset(order, SidebarTab.Browser, SidebarTab.Inspiration, 700, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown|stale|invalid")]
    public void ParseOrder_falls_back_to_default_for_missing_or_stale_values(string? stored)
    {
        Assert.Equal(SidebarTabStripLogic.DefaultOrder, SidebarTabStripLogic.ParseOrder(stored));
    }

    [Fact]
    public void ParseOrder_preserves_custom_order_drops_stale_ids_deduplicates_and_appends_missing_tabs()
    {
        var resolved = SidebarTabStripLogic.ParseOrder(" terminal | legacy-tab | COST | terminal | files ");

        Assert.Equal(
            [SidebarTab.Terminal, SidebarTab.Cost, SidebarTab.Files, SidebarTab.Inspiration, SidebarTab.Browser, SidebarTab.Tasks, SidebarTab.Git],
            resolved);

        var serialized = SidebarTabStripLogic.SerializeOrder(resolved);
        Assert.Equal("terminal|cost|files|inspiration|browser|tasks|git", serialized);
        Assert.Equal(resolved, SidebarTabStripLogic.ParseOrder(serialized));
    }

    [Fact]
    public void Legacy_order_appends_tasks_and_git_without_reordering_existing_tabs()
    {
        var order = SidebarTabStripLogic.ParseOrder("terminal|cost|browser|files|inspiration");
        Assert.Equal([SidebarTab.Terminal, SidebarTab.Cost, SidebarTab.Browser,
            SidebarTab.Files, SidebarTab.Inspiration, SidebarTab.Tasks, SidebarTab.Git], order);
        Assert.DoesNotContain(SidebarTab.Tasks, SidebarTabStripLogic.ParseHidden("terminal,cost"));
        Assert.DoesNotContain(SidebarTab.Git, SidebarTabStripLogic.ParseHidden("terminal,cost"));
    }

    [Fact]
    public void Hiding_selected_tasks_falls_back_and_settings_allow_tasks_as_the_only_tab()
    {
        var order = SidebarTabStripLogic.ParseOrder("tasks|browser|inspiration|files|cost|terminal|git");
        var hiddenTasks = SidebarTabStripLogic.ParseHidden("tasks,browser");
        Assert.Equal(SidebarTab.Inspiration,
            SidebarTabStripLogic.ResolveVisibleTab(order, hiddenTasks, SidebarTab.Tasks));
        var onlyTasks = SidebarTabStripLogic.ParseHidden("inspiration,files,cost,browser,terminal,git");
        Assert.Equal(SidebarTab.Tasks,
            SidebarTabStripLogic.ResolveVisibleTab(order, onlyTasks, SidebarTab.Inspiration));
        Assert.Equal(SidebarTab.Tasks,
            SidebarTabStripLogic.ResolveVisibleTab(order, onlyTasks, SidebarTab.Tasks));

        var moved = SidebarTabStripLogic.MoveVisibleAdjacent(order, new HashSet<SidebarTab>(), SidebarTab.Tasks, 1);
        Assert.NotNull(moved);
        Assert.Equal("browser|tasks|inspiration|files|cost|terminal|git", SidebarTabStripLogic.SerializeOrder(moved));
    }

    [Fact]
    public async Task Tab_order_persists_across_repository_restart_and_stays_local_only()
    {
        Assert.False(SyncScopePolicy.IsAllowedSetting(SidebarTabStripLogic.OrderSettingKey));

        var tempDir = Directory.CreateTempSubdirectory("llmgw-sidebar-tabs-");
        var directories = new LocalAppDataDirectoryProvider("data", tempDir.FullName);
        var databasePath = Path.GetFullPath(directories.GetFilePath("gateway.db"));
        try
        {
            var customOrder = new[]
            {
                SidebarTab.Browser,
                SidebarTab.Terminal,
                SidebarTab.Inspiration,
                SidebarTab.Cost,
                SidebarTab.Tasks,
                SidebarTab.Git,
                SidebarTab.Files
            };

            var writer = new SqliteGatewayConfigurationRepository(directories);
            await writer.InitializeAsync();
            await writer.SetAppSettingAsync(
                SidebarTabStripLogic.OrderSettingKey,
                SidebarTabStripLogic.SerializeOrder(customOrder));

            var reader = new SqliteGatewayConfigurationRepository(directories);
            await reader.InitializeAsync();
            var stored = await reader.GetAppSettingAsync(SidebarTabStripLogic.OrderSettingKey);
            Assert.Equal(customOrder, SidebarTabStripLogic.ParseOrder(stored));
        }
        finally
        {
            using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                SqliteConnection.ClearPool(connection);
            }
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Fixed_width_strip_maintains_constant_width_and_enables_horizontal_scroll_at_narrow_widths()
    {
        var count = SidebarTabStripLogic.DefaultOrder.Count;
        var stripWidth = SidebarTabStripLogic.ComputeStripWidth(count);
        Assert.Equal(7 * SidebarTabStripLogic.FixedTabWidthDip + 6 * SidebarTabStripLogic.TabSpacingDip, stripWidth);

        Assert.True(SidebarTabStripLogic.NeedsHorizontalScroll(viewportWidthDip: 272, tabCount: count));
        Assert.False(SidebarTabStripLogic.NeedsHorizontalScroll(viewportWidthDip: 520, tabCount: count));
        Assert.False(SidebarTabStripLogic.NeedsHorizontalScroll(viewportWidthDip: stripWidth, tabCount: count));
    }

    [Fact]
    public void Insertion_slot_target_index_and_indicator_offset_compute_expected_positions()
    {
        Assert.Equal(0, SidebarTabStripLogic.CalculateInsertionSlot(10, 5));
        Assert.Equal(1, SidebarTabStripLogic.CalculateInsertionSlot(50, 5));
        Assert.Equal(5, SidebarTabStripLogic.CalculateInsertionSlot(400, 5));

        Assert.Equal(0, SidebarTabStripLogic.CalculateTargetIndex(sourceIndex: 2, insertionSlot: 0, tabCount: 5));
        Assert.Equal(2, SidebarTabStripLogic.CalculateTargetIndex(sourceIndex: 2, insertionSlot: 2, tabCount: 5));
        Assert.Equal(2, SidebarTabStripLogic.CalculateTargetIndex(sourceIndex: 2, insertionSlot: 3, tabCount: 5));
        Assert.Equal(4, SidebarTabStripLogic.CalculateTargetIndex(sourceIndex: 1, insertionSlot: 5, tabCount: 5));

        Assert.Equal(0, SidebarTabStripLogic.CalculateDropIndicatorOffsetX(0, 5));
        Assert.Equal(63.0, SidebarTabStripLogic.CalculateDropIndicatorOffsetX(1, 5));
        Assert.Equal(SidebarTabStripLogic.ComputeStripWidth(5) - SidebarTabStripLogic.DropIndicatorWidthDip,
            SidebarTabStripLogic.CalculateDropIndicatorOffsetX(5, 5));

        Assert.True(SidebarTabStripLogic.CalculateEdgeAutoScrollDelta(10, 272, 54) < 0);
        Assert.True(SidebarTabStripLogic.CalculateEdgeAutoScrollDelta(260, 272, 54) > 0);
        Assert.Equal(0, SidebarTabStripLogic.CalculateEdgeAutoScrollDelta(136, 272, 54));
        Assert.Equal(0, SidebarTabStripLogic.CalculateEdgeAutoScrollDelta(10, 400, 0));
    }

    [Fact]
    public void Ordinary_click_does_not_suppress_navigation_and_large_early_move_cancels_hold()
    {
        var state = new SidebarTabDragStateMachine();

        Assert.True(state.OnPointerPressed(SidebarTab.Files, sourceIndex: 1, pointerId: 11, pressX: 80, pressY: 16));
        Assert.Equal(SidebarTabDragPhase.PendingHold, state.Phase);

        var release = state.OnPointerReleased(11);
        Assert.Equal(SidebarTabDragReleaseKind.OrdinaryClick, release.Kind);
        Assert.Equal(SidebarTabDragPhase.Idle, state.Phase);
        Assert.False(state.TryConsumeSuppressedClick(SidebarTab.Files));

        Assert.True(state.OnPointerPressed(SidebarTab.Cost, sourceIndex: 2, pointerId: 12, pressX: 140, pressY: 16));
        Assert.Equal(SidebarTabMoveAction.CancelHold, state.OnPointerMoved(12, 160, 16, 160, tabCount: 5));
        Assert.Equal(SidebarTabDragPhase.Idle, state.Phase);
        Assert.False(state.OnHoldElapsed());
        Assert.False(state.TryConsumeSuppressedClick(SidebarTab.Cost));
    }

    [Fact]
    public void Long_press_drag_reorders_without_activating_tab_and_cancel_leaves_order_unchanged()
    {
        var state = new SidebarTabDragStateMachine();

        Assert.True(state.OnPointerPressed(SidebarTab.Inspiration, sourceIndex: 0, pointerId: 21, pressX: 30, pressY: 16));
        // Small pointer jitter before hold elapses stays in PendingHold.
        Assert.Equal(SidebarTabMoveAction.None, state.OnPointerMoved(21, 33, 18, 33, tabCount: 5));
        Assert.True(state.OnHoldElapsed());
        Assert.Equal(SidebarTabDragPhase.Dragging, state.Phase);

        // Move across to the end of the strip.
        Assert.Equal(SidebarTabMoveAction.UpdateDrag, state.OnPointerMoved(21, 320, 16, 320, tabCount: 5));
        Assert.Equal(5, state.InsertionSlot);
        Assert.Equal(4, state.TargetIndex);

        var commit = state.OnPointerReleased(21);
        Assert.Equal(SidebarTabDragReleaseKind.CommitReorder, commit.Kind);
        Assert.Equal(0, commit.SourceIndex);
        Assert.Equal(4, commit.TargetIndex);
        Assert.True(state.TryConsumeSuppressedClick(SidebarTab.Inspiration));
        Assert.False(state.TryConsumeSuppressedClick(SidebarTab.Inspiration));

        // Cancelling an active drag suppresses the trailing click and performs no reorder.
        Assert.True(state.OnPointerPressed(SidebarTab.Browser, sourceIndex: 3, pointerId: 22, pressX: 220, pressY: 16));
        Assert.True(state.OnHoldElapsed());
        Assert.True(state.Cancel());
        Assert.Equal(SidebarTabDragPhase.Idle, state.Phase);
        Assert.True(state.TryConsumeSuppressedClick(SidebarTab.Browser));
    }

    [Fact]
    public void Dragging_tasks_from_the_end_reorders_without_activating_the_page()
    {
        var order = SidebarTabStripLogic.NormalizeOrder(null);
        var state = new SidebarTabDragStateMachine();
        var tasksIndex = Array.IndexOf(order, SidebarTab.Tasks);
        Assert.True(state.OnPointerPressed(SidebarTab.Tasks, tasksIndex, 22, 360, 16));
        Assert.True(state.OnHoldElapsed());
        Assert.Equal(SidebarTabMoveAction.UpdateDrag, state.OnPointerMoved(22, 2, 16, 2, order.Length));
        var release = state.OnPointerReleased(22);
        Assert.Equal(SidebarTabDragReleaseKind.CommitReorder, release.Kind);
        Assert.Equal(SidebarTab.Tasks, SidebarTabStripLogic.Move(order, release.SourceIndex, release.TargetIndex)[0]);
        Assert.True(state.TryConsumeSuppressedClick(SidebarTab.Tasks));
    }

    [Fact]
    public void InspirationWindow_xaml_uses_fixed_width_scrollable_tabs_and_pinned_hamburger()
    {
        var repoRoot = FindRepositoryRoot();
        var doc = XDocument.Load(Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationWindow.xaml"));
        var ns = doc.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var header = doc.Descendants(ns + "Grid")
            .Single(element => (string?)element.Attribute(x + "Name") == "TabHeader");
        Assert.Equal("*,Auto", (string?)header.Attribute("ColumnDefinitions"));

        var scroller = header.Elements(ns + "ScrollViewer").Single();
        Assert.Equal("TabStripScrollViewer", (string?)scroller.Attribute(x + "Name"));
        Assert.Equal("Enabled", (string?)scroller.Attribute("HorizontalScrollMode"));
        Assert.Equal("Disabled", (string?)scroller.Attribute("VerticalScrollMode"));

        var stripPanel = scroller.Descendants(ns + "StackPanel")
            .Single(element => (string?)element.Attribute(x + "Name") == "TabStripPanel");
        Assert.Equal("Horizontal", (string?)stripPanel.Attribute("Orientation"));

        var tabs = stripPanel.Elements(ns + "ToggleButton").ToList();
        Assert.Equal(["灵感", "文件", "成本", "浏览器", "终端", "任务", "Git"],
            tabs.Select(t => (string?)t.Attribute("Content") ?? (string?)t.Attribute("AutomationProperties.Name")));
        foreach (var tab in tabs)
        {
            Assert.Equal("62", (string?)tab.Attribute("Width"));
            Assert.Equal("62", (string?)tab.Attribute("MinWidth"));
            Assert.Equal("62", (string?)tab.Attribute("MaxWidth"));
            Assert.NotEqual("Stretch", (string?)tab.Attribute("HorizontalAlignment"));
        }

        Assert.Single(scroller.Descendants(ns + "Border"), border => (string?)border.Attribute(x + "Name") == "TabDropIndicator");

        var hamburger = header.Elements(ns + "Button")
            .Single(button => (string?)button.Attribute(x + "Name") == "PageNavigationButton");
        Assert.Equal("0", (string?)scroller.Attribute("Grid.Column"));
        Assert.Equal("1", (string?)hamburger.Attribute("Grid.Column"));
        Assert.Equal("32", (string?)hamburger.Attribute("Width"));
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }

        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
