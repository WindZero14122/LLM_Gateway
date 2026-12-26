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
    BrowserToolbarDwell = 2,
    FilesToolbarDwell = 3,
    GitMenuDwell = 4
}

public enum SidebarHeaderActivationSource
{
    KeyboardOrAssistive = 0,
    Mouse = 1,
    TouchOrPen = 2
}

public enum SidebarFilesHeaderClickAction
{
    None = 0,
    NavigateBack = 1,
    ToggleToolbar = 2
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

    public static SidebarFilesHeaderClickAction ResolveFilesHeaderClickAction(
        SidebarHeaderAction headerAction,
        SidebarHeaderActivationSource activationSource)
    {
        if (headerAction == SidebarHeaderAction.Back)
            return SidebarFilesHeaderClickAction.NavigateBack;

        return activationSource == SidebarHeaderActivationSource.Mouse
            ? SidebarFilesHeaderClickAction.None
            : SidebarFilesHeaderClickAction.ToggleToolbar;
    }

    public static SidebarHamburgerHoverBehavior ResolveHamburgerHoverBehavior(
        SidebarHeaderAction headerAction,
        SidebarTab selectedTab,
        bool isProjectPickerOpen,
        bool isMousePointer)
    {
        if (selectedTab == SidebarTab.Files)
        {
            return isMousePointer
                ? SidebarHamburgerHoverBehavior.FilesToolbarDwell
                : SidebarHamburgerHoverBehavior.None;
        }

        if (headerAction != SidebarHeaderAction.ProjectMenu)
            return SidebarHamburgerHoverBehavior.None;
        if (isProjectPickerOpen)
            return SidebarHamburgerHoverBehavior.ProjectMenu;
        if (selectedTab == SidebarTab.Git)
            return isMousePointer ? SidebarHamburgerHoverBehavior.GitMenuDwell : SidebarHamburgerHoverBehavior.None;
        if (selectedTab == SidebarTab.Browser)
            return isMousePointer
                ? SidebarHamburgerHoverBehavior.BrowserToolbarDwell
                : SidebarHamburgerHoverBehavior.None;
        return SidebarHamburgerHoverBehavior.ProjectMenu;
    }
}
