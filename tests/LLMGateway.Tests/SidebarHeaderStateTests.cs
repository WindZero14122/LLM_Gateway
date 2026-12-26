using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarHeaderStateTests
{
    [Theory]
    [InlineData(SidebarHeaderAction.ProjectMenu, 1, 1, true)]
    [InlineData(SidebarHeaderAction.ProjectMenu, 1, 2, false)]
    [InlineData(SidebarHeaderAction.CancelSelection, 1, 1, false)]
    [InlineData(SidebarHeaderAction.Back, 1, 1, false)]
    public void Menu_request_requires_current_version_and_menu_action(
        SidebarHeaderAction action, long requestVersion, long currentVersion, bool expected)
        => Assert.Equal(expected, SidebarHeaderState.CanOpenProjectMenu(action, requestVersion, currentVersion));

    [Fact]
    public void Old_menu_request_stays_invalid_after_selection_is_cancelled()
    {
        const long requestVersion = 1;
        const long currentVersionAfterEnteringSelection = 2;
        Assert.False(SidebarHeaderState.CanOpenProjectMenu(
            SidebarHeaderAction.CancelSelection, requestVersion, currentVersionAfterEnteringSelection));
        Assert.False(SidebarHeaderState.CanOpenProjectMenu(
            SidebarHeaderAction.ProjectMenu, requestVersion, currentVersionAfterEnteringSelection));
    }

    [Theory]
    [InlineData(SidebarPageLevel.Primary, false, false, SidebarHeaderAction.ProjectMenu)]
    [InlineData(SidebarPageLevel.Primary, false, true, SidebarHeaderAction.ProjectMenu)]
    [InlineData(SidebarPageLevel.Primary, true, false, SidebarHeaderAction.ProjectMenu)]
    [InlineData(SidebarPageLevel.Primary, true, true, SidebarHeaderAction.CancelSelection)]
    [InlineData(SidebarPageLevel.Secondary, false, false, SidebarHeaderAction.Back)]
    [InlineData(SidebarPageLevel.Secondary, false, true, SidebarHeaderAction.Back)]
    [InlineData(SidebarPageLevel.Secondary, true, false, SidebarHeaderAction.Back)]
    [InlineData(SidebarPageLevel.Secondary, true, true, SidebarHeaderAction.Back)]
    public void Resolve_returns_the_action_for_each_level_and_page_state(
        SidebarPageLevel pageLevel,
        bool inspirationPageActive,
        bool mergeSelectionActive,
        SidebarHeaderAction expected)
    {
        Assert.Equal(expected, SidebarHeaderState.Resolve(pageLevel, inspirationPageActive, mergeSelectionActive));
    }

    [Fact]
    public void Returning_from_secondary_page_restores_cancel_selection_action()
    {
        Assert.Equal(
            SidebarHeaderAction.CancelSelection,
            SidebarHeaderState.Resolve(SidebarPageLevel.Primary, inspirationPageActive: true, mergeSelectionActive: true));
        Assert.Equal(
            SidebarHeaderAction.Back,
            SidebarHeaderState.Resolve(SidebarPageLevel.Secondary, inspirationPageActive: true, mergeSelectionActive: true));
        Assert.Equal(
            SidebarHeaderAction.CancelSelection,
            SidebarHeaderState.Resolve(SidebarPageLevel.Primary, inspirationPageActive: true, mergeSelectionActive: true));
    }

    [Fact]
    public void Switching_between_inspiration_and_cost_pages_round_trips_the_header_action()
    {
        Assert.Equal(
            SidebarHeaderAction.CancelSelection,
            SidebarHeaderState.Resolve(SidebarPageLevel.Primary, inspirationPageActive: true, mergeSelectionActive: true));
        Assert.Equal(
            SidebarHeaderAction.ProjectMenu,
            SidebarHeaderState.Resolve(SidebarPageLevel.Primary, inspirationPageActive: false, mergeSelectionActive: true));
        Assert.Equal(
            SidebarHeaderAction.CancelSelection,
            SidebarHeaderState.Resolve(SidebarPageLevel.Primary, inspirationPageActive: true, mergeSelectionActive: true));
    }

    [Fact]
    public void Cancelling_selection_restores_project_menu_action()
    {
        Assert.Equal(
            SidebarHeaderAction.CancelSelection,
            SidebarHeaderState.Resolve(SidebarPageLevel.Primary, inspirationPageActive: true, mergeSelectionActive: true));
        Assert.Equal(
            SidebarHeaderAction.ProjectMenu,
            SidebarHeaderState.Resolve(SidebarPageLevel.Primary, inspirationPageActive: true, mergeSelectionActive: false));
    }

    [Theory]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Inspiration, false, true, SidebarHamburgerHoverBehavior.ProjectMenu)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Files, false, true, SidebarHamburgerHoverBehavior.FilesToolbarDwell)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Files, false, false, SidebarHamburgerHoverBehavior.None)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Files, true, true, SidebarHamburgerHoverBehavior.FilesToolbarDwell)]
    [InlineData(SidebarHeaderAction.Back, SidebarTab.Files, false, true, SidebarHamburgerHoverBehavior.FilesToolbarDwell)]
    [InlineData(SidebarHeaderAction.Back, SidebarTab.Files, false, false, SidebarHamburgerHoverBehavior.None)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Cost, false, true, SidebarHamburgerHoverBehavior.ProjectMenu)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Terminal, false, true, SidebarHamburgerHoverBehavior.ProjectMenu)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Git, false, true, SidebarHamburgerHoverBehavior.GitMenuDwell)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Git, false, false, SidebarHamburgerHoverBehavior.None)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Git, true, true, SidebarHamburgerHoverBehavior.ProjectMenu)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Browser, false, true, SidebarHamburgerHoverBehavior.BrowserToolbarDwell)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Browser, false, false, SidebarHamburgerHoverBehavior.None)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Browser, true, true, SidebarHamburgerHoverBehavior.ProjectMenu)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarTab.Browser, true, false, SidebarHamburgerHoverBehavior.ProjectMenu)]
    [InlineData(SidebarHeaderAction.Back, SidebarTab.Browser, false, true, SidebarHamburgerHoverBehavior.None)]
    [InlineData(SidebarHeaderAction.CancelSelection, SidebarTab.Inspiration, false, true, SidebarHamburgerHoverBehavior.None)]
    public void Hamburger_hover_routes_mouse_dwell_on_browser_and_files_never_opening_project_menu_on_files(
        SidebarHeaderAction headerAction,
        SidebarTab selectedTab,
        bool isProjectPickerOpen,
        bool isMousePointer,
        SidebarHamburgerHoverBehavior expected)
    {
        Assert.Equal(
            expected,
            SidebarHeaderState.ResolveHamburgerHoverBehavior(
                headerAction,
                selectedTab,
                isProjectPickerOpen,
                isMousePointer));
    }

    [Theory]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarHeaderActivationSource.Mouse, SidebarFilesHeaderClickAction.None)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarHeaderActivationSource.KeyboardOrAssistive, SidebarFilesHeaderClickAction.ToggleToolbar)]
    [InlineData(SidebarHeaderAction.ProjectMenu, SidebarHeaderActivationSource.TouchOrPen, SidebarFilesHeaderClickAction.ToggleToolbar)]
    [InlineData(SidebarHeaderAction.Back, SidebarHeaderActivationSource.Mouse, SidebarFilesHeaderClickAction.NavigateBack)]
    [InlineData(SidebarHeaderAction.Back, SidebarHeaderActivationSource.KeyboardOrAssistive, SidebarFilesHeaderClickAction.NavigateBack)]
    [InlineData(SidebarHeaderAction.Back, SidebarHeaderActivationSource.TouchOrPen, SidebarFilesHeaderClickAction.NavigateBack)]
    [InlineData(SidebarHeaderAction.CancelSelection, SidebarHeaderActivationSource.Mouse, SidebarFilesHeaderClickAction.None)]
    public void Files_header_click_ignores_mouse_for_toolbar_preserves_back_and_keeps_keyboard_assistive_touch_access(
        SidebarHeaderAction headerAction,
        SidebarHeaderActivationSource activationSource,
        SidebarFilesHeaderClickAction expected)
    {
        Assert.Equal(
            expected,
            SidebarHeaderState.ResolveFilesHeaderClickAction(headerAction, activationSource));
    }
}
