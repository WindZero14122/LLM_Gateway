namespace LLMGateway.App;

internal readonly record struct SidebarBrowserToolbarSignals(
    bool IsPinned,
    bool HasActivePage,
    bool HasStatusBanner,
    bool IsPointerOnTrigger,
    bool IsPointerInToolbar,
    bool IsAddressBoxFocused,
    bool IsFlyoutOpen,
    bool IsFindBarOpen)
{
    public bool RequiresExpandedToolbar
        => IsPinned || !HasActivePage || HasStatusBanner || IsAddressBoxFocused || IsFlyoutOpen || IsFindBarOpen;
}

internal sealed class SidebarBrowserToolbarState
{
    public static readonly TimeSpan DefaultDwellDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan DefaultCollapseDelay = TimeSpan.FromMilliseconds(300);

    private TimeSpan? _dwellDeadline;
    private TimeSpan? _collapseDeadline;

    public bool IsExpanded { get; private set; } = true;
    public bool IsDwellPending => _dwellDeadline.HasValue;

    public TimeSpan? GetRemainingDwellDelay(TimeSpan now)
    {
        if (!_dwellDeadline.HasValue) return null;
        var remaining = _dwellDeadline.Value - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public TimeSpan? GetRemainingCollapseDelay(TimeSpan now)
    {
        if (!_collapseDeadline.HasValue) return null;
        var remaining = _collapseDeadline.Value - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public bool Update(SidebarBrowserToolbarSignals signals, TimeSpan now, bool collapseImmediately = false)
    {
        if (signals.RequiresExpandedToolbar)
        {
            _dwellDeadline = null;
            _collapseDeadline = null;
            IsExpanded = true;
            return IsExpanded;
        }

        if (signals.IsPointerInToolbar && IsExpanded)
        {
            _dwellDeadline = null;
            _collapseDeadline = null;
            return IsExpanded;
        }

        if (signals.IsPointerOnTrigger)
        {
            if (IsExpanded)
            {
                _dwellDeadline = null;
                _collapseDeadline = null;
                return IsExpanded;
            }

            _collapseDeadline = null;
            _dwellDeadline ??= now + DefaultDwellDelay;
            if (now >= _dwellDeadline.Value)
            {
                _dwellDeadline = null;
                IsExpanded = true;
            }

            return IsExpanded;
        }

        _dwellDeadline = null;
        if (!IsExpanded)
        {
            _collapseDeadline = null;
            return false;
        }

        _collapseDeadline ??= now + DefaultCollapseDelay;
        if (collapseImmediately || now >= _collapseDeadline.Value)
        {
            _collapseDeadline = null;
            IsExpanded = false;
        }

        return IsExpanded;
    }
}

internal sealed class SidebarBrowserHoverTracker
{
    public bool IsPointerOnTrigger { get; private set; }
    public bool IsPointerInToolbar { get; private set; }
    public bool IsPointerOver => IsPointerOnTrigger || IsPointerInToolbar;

    public void EnterTrigger() => IsPointerOnTrigger = true;
    public void ExitTrigger() => IsPointerOnTrigger = false;
    public void EnterToolbar() => IsPointerInToolbar = true;
    public void ExitToolbar() => IsPointerInToolbar = false;

    public void Reset()
    {
        IsPointerOnTrigger = false;
        IsPointerInToolbar = false;
    }
}

internal readonly record struct SidebarBrowserViewportLayout(
    bool IsDocked,
    bool IsToolbarHitTestVisible,
    int ToolbarRowSpan)
{
    public static SidebarBrowserViewportLayout Resolve(
        bool isPinned,
        bool hasActivePage,
        bool isExpanded)
    {
        var isDocked = isPinned || !hasActivePage;
        return new SidebarBrowserViewportLayout(
            IsDocked: isDocked,
            IsToolbarHitTestVisible: isDocked || isExpanded,
            ToolbarRowSpan: isDocked ? 1 : 2);
    }
}
