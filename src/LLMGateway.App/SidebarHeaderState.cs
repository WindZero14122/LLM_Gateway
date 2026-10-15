namespace LLMGateway.App;

public enum SidebarHeaderAction
{
    ProjectMenu,
    Back,
    CancelSelection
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
}
