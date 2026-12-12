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
    AnimateReopen = 2,
    AnimateClose = 3,
    HideImmediate = 4
}

internal readonly record struct SidebarProjectPickerAnimationFrame(
    double Opacity,
    double OffsetYDip);

internal static class SidebarProjectPickerState
{
    public const double ExitEndOffsetYDip = -8.0;
    public static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan ReopenDuration = TimeSpan.FromMilliseconds(120);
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
            SidebarProjectPickerVisualPhase.Closing =>
                animationsEnabled
                    ? SidebarProjectPickerTransitionAction.AnimateReopen
                    : SidebarProjectPickerTransitionAction.ShowImmediate,
            SidebarProjectPickerVisualPhase.Closed =>
                SidebarProjectPickerTransitionAction.ShowImmediate,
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

    public static SidebarProjectPickerAnimationFrame ResolveReopenStartFrame(
        double currentOpacity,
        double currentOffsetYDip)
        => new(ClampOpacity(currentOpacity), ClampOffsetY(currentOffsetYDip));

    public static SidebarProjectPickerAnimationFrame ResolveExitStartFrame(
        double currentOpacity,
        double currentOffsetYDip)
        => new(ClampOpacity(currentOpacity), ClampOffsetY(currentOffsetYDip));

    private static double ClampOpacity(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 1.0;

    private static double ClampOffsetY(double value)
        => double.IsFinite(value) ? Math.Clamp(value, ExitEndOffsetYDip, 0.0) : 0.0;
}
