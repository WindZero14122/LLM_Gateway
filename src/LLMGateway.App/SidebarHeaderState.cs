namespace LLMGateway.App;

public enum SidebarHeaderAction
{
    ProjectMenu,
    Back,
    CancelSelection
}

public enum SidebarHamburgerHoverBehavior
{
    None = 0,
    ProjectMenu = 1,
    BrowserToolbarDwell = 2
}

public static class SidebarHeaderState
{
    public static SidebarHeaderAction Resolve(
        SidebarPageLevel pageLevel, bool inspirationPageActive, bool mergeSelectionActive)
        => pageLevel == SidebarPageLevel.Secondary
            ? SidebarHeaderAction.Back
            : inspirationPageActive && mergeSelectionActive
                ? SidebarHeaderAction.CancelSelection
                : SidebarHeaderAction.ProjectMenu;

    public static bool CanOpenProjectMenu(SidebarHeaderAction action, long requestVersion, long currentVersion)
        => action == SidebarHeaderAction.ProjectMenu && requestVersion == currentVersion;

    public static SidebarHamburgerHoverBehavior ResolveHamburgerHoverBehavior(
        SidebarHeaderAction headerAction,
        SidebarTab selectedTab,
        bool isProjectPickerOpen,
        bool isMousePointer)
    {
        if (headerAction != SidebarHeaderAction.ProjectMenu)
            return SidebarHamburgerHoverBehavior.None;
        if (isProjectPickerOpen)
            return SidebarHamburgerHoverBehavior.ProjectMenu;
        if (selectedTab == SidebarTab.Browser)
            return isMousePointer
                ? SidebarHamburgerHoverBehavior.BrowserToolbarDwell
                : SidebarHamburgerHoverBehavior.None;
        return SidebarHamburgerHoverBehavior.ProjectMenu;
    }
}
