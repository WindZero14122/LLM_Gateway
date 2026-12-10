namespace LLMGateway.App;

internal readonly record struct SidebarBrowserToolbarSignals(
    bool IsPinned,
    bool HasActivePage,
    bool HasStatusBanner,
    bool IsPointerInHotZoneOrToolbar,
    bool IsAddressBoxFocused,
    bool IsFlyoutOpen,
    bool IsFindBarOpen)
{
    public bool RequiresExpandedToolbar
        => IsPinned || !HasActivePage || HasStatusBanner || IsAddressBoxFocused || IsFlyoutOpen || IsFindBarOpen;
}

internal sealed class SidebarBrowserToolbarState
{
    public static readonly TimeSpan DefaultCollapseDelay = TimeSpan.FromMilliseconds(300);

    private TimeSpan? _collapseDeadline;

    public bool IsExpanded { get; private set; } = true;

    public bool Update(SidebarBrowserToolbarSignals signals, TimeSpan now)
    {
        if (signals.RequiresExpandedToolbar)
        {
            _collapseDeadline = null;
            IsExpanded = true;
            return IsExpanded;
        }

        if (signals.IsPointerInHotZoneOrToolbar)
        {
            _collapseDeadline = null;
            IsExpanded = true;
            return IsExpanded;
        }

        if (!IsExpanded) return false;

        _collapseDeadline ??= now + DefaultCollapseDelay;
        if (now >= _collapseDeadline.Value)
        {
            _collapseDeadline = null;
            IsExpanded = false;
        }

        return IsExpanded;
    }
}

internal sealed class SidebarBrowserHoverTracker
{
    public bool IsPointerInHotZone { get; private set; }
    public bool IsPointerInToolbar { get; private set; }
    public bool IsPointerOver => IsPointerInHotZone || IsPointerInToolbar;

    public void EnterHotZone() => IsPointerInHotZone = true;
    public void ExitHotZone() => IsPointerInHotZone = false;
    public void EnterToolbar() => IsPointerInToolbar = true;
    public void ExitToolbar() => IsPointerInToolbar = false;

    public void Reset()
    {
        IsPointerInHotZone = false;
        IsPointerInToolbar = false;
    }
}

internal readonly record struct SidebarBrowserViewportLayout(
    bool IsDocked,
    bool ShowHotZone,
    bool ShowHotZoneHint,
    bool IsToolbarHitTestVisible,
    int ToolbarRowSpan)
{
    public const double HoverRevealTargetHeightDip = 18;

    public static SidebarBrowserViewportLayout Resolve(
        bool isPinned,
        bool hasActivePage,
        bool isExpanded)
    {
        var isDocked = isPinned || !hasActivePage;
        return new SidebarBrowserViewportLayout(
            IsDocked: isDocked,
            ShowHotZone: !isDocked,
            ShowHotZoneHint: !isDocked && !isExpanded,
            IsToolbarHitTestVisible: isDocked || isExpanded,
            ToolbarRowSpan: isDocked ? 1 : 2);
    }
}
