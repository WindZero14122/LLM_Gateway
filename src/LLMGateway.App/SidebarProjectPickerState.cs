namespace LLMGateway.App;

internal enum SidebarProjectPickerVisualPhase
{
    Closed = 0,
    Opening = 1,
    Open = 2,
    Closing = 3
}

internal enum SidebarProjectPickerTransitionAction
{
    None = 0,
    ShowImmediate = 1,
    AnimateOpen = 2,
    AnimateClose = 3,
    HideImmediate = 4
}

internal static class SidebarProjectPickerState
{
    public static readonly TimeSpan ExitGuardMargin = TimeSpan.FromMilliseconds(150);

    public static bool IsLogicallyOpen(SidebarProjectPickerVisualPhase phase)
        => phase is SidebarProjectPickerVisualPhase.Opening or SidebarProjectPickerVisualPhase.Open;

    public static bool ShouldSuppressDismissal(bool isElementSelectionActive)
        => isElementSelectionActive;

    public static SidebarProjectPickerTransitionAction ResolveShowAction(
        SidebarProjectPickerVisualPhase currentPhase,
        bool animationsEnabled)
    {
        return currentPhase switch
        {
            SidebarProjectPickerVisualPhase.Closed or SidebarProjectPickerVisualPhase.Closing =>
                animationsEnabled
                    ? SidebarProjectPickerTransitionAction.AnimateOpen
                    : SidebarProjectPickerTransitionAction.ShowImmediate,
            SidebarProjectPickerVisualPhase.Opening =>
                animationsEnabled
                    ? SidebarProjectPickerTransitionAction.None
                    : SidebarProjectPickerTransitionAction.ShowImmediate,
            _ => SidebarProjectPickerTransitionAction.None
        };
    }

    public static SidebarProjectPickerTransitionAction ResolveHideAction(
        SidebarProjectPickerVisualPhase currentPhase,
        bool hideImmediately,
        bool animationsEnabled,
        bool isElementSelectionActive)
    {
        if (!hideImmediately && ShouldSuppressDismissal(isElementSelectionActive))
            return SidebarProjectPickerTransitionAction.None;

        return currentPhase switch
        {
            SidebarProjectPickerVisualPhase.Closed =>
                SidebarProjectPickerTransitionAction.None,
            SidebarProjectPickerVisualPhase.Closing =>
                hideImmediately || !animationsEnabled
                    ? SidebarProjectPickerTransitionAction.HideImmediate
                    : SidebarProjectPickerTransitionAction.None,
            _ => hideImmediately || !animationsEnabled
                ? SidebarProjectPickerTransitionAction.HideImmediate
                : SidebarProjectPickerTransitionAction.AnimateClose
        };
    }
}
