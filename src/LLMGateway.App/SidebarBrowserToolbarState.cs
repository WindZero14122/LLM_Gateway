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
