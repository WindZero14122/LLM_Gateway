namespace LLMGateway.App;

internal enum SidebarBrowserAddressEscapeAction
{
    None = 0,
    CloseSuggestionList = 1,
    CollapseToolbar = 2
}

internal enum SidebarBrowserToolbarFocusTarget
{
    None = 0,
    Tabs = 1,
    Address = 2
}

internal sealed class SidebarBrowserToolbarKeyboardReveal
{
    private SidebarBrowserToolbarFocusTarget _target;

    public bool IsPending => _target != SidebarBrowserToolbarFocusTarget.None;

    public void Request(SidebarBrowserToolbarFocusTarget target) => _target = target;

    public void Cancel() => _target = SidebarBrowserToolbarFocusTarget.None;

    public SidebarBrowserToolbarFocusTarget TakeWhenInteractive(bool interactive)
    {
        if (!interactive) return SidebarBrowserToolbarFocusTarget.None;
        var target = _target;
        Cancel();
        return target;
    }
}

internal enum SidebarBrowserToolbarVisualPhase
{
    Closed = 0,
    Opening = 1,
    Open = 2,
    Closing = 3
}

internal enum SidebarBrowserToolbarTransitionAction
{
    None = 0,
    AnimateOpen = 1,
    ShowImmediate = 2,
    AnimateClose = 3,
    HideImmediate = 4
}

internal readonly record struct SidebarBrowserViewModeCheckedState(
    bool IsDesktopChecked,
    bool IsMobileChecked);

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

// The browser and file toolbars and project menu travel their full visible height.
internal readonly record struct SidebarTopSlide(double From, double To)
{
    internal static readonly TimeSpan EntranceDuration = TimeSpan.FromMilliseconds(210);
    internal static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(170);

    internal static SidebarTopSlide Resolve(
        double panelHeight, double hostHeight, double currentY, bool opening, bool fromClosed = false)
    {
        var available = double.IsFinite(hostHeight) ? Math.Max(0, hostHeight) : 0;
        var hidden = double.IsFinite(panelHeight) && panelHeight > 0
            ? -Math.Min(panelHeight, available)
            : -available;
        var offset = double.IsFinite(currentY) ? Math.Clamp(currentY, hidden, 0) : 0;
        return new(opening && fromClosed ? hidden : offset, opening ? 0 : hidden);
    }
}

internal sealed class SidebarBrowserToolbarState
{
    public const double InlineZoomLabelMinimumRowWidthDip = 268.0;
    public const double InlineViewModeLabelMinimumRowWidthDip = InlineZoomLabelMinimumRowWidthDip;
    public static readonly TimeSpan DefaultDwellDelay = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan DefaultCollapseDelay = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan ExitGuardMargin = TimeSpan.FromMilliseconds(150);

    public static bool IsLogicallyOpen(SidebarBrowserToolbarVisualPhase phase)
        => phase is SidebarBrowserToolbarVisualPhase.Opening or SidebarBrowserToolbarVisualPhase.Open;

    public static SidebarBrowserToolbarTransitionAction ResolveTransitionAction(
        SidebarBrowserToolbarVisualPhase currentPhase,
        bool shouldBeOpen,
        bool hideImmediately,
        bool animationsEnabled)
    {
        if (hideImmediately) shouldBeOpen = false;

        if (shouldBeOpen)
        {
            return currentPhase switch
            {
                SidebarBrowserToolbarVisualPhase.Closed or SidebarBrowserToolbarVisualPhase.Closing =>
                    animationsEnabled
                        ? SidebarBrowserToolbarTransitionAction.AnimateOpen
                        : SidebarBrowserToolbarTransitionAction.ShowImmediate,
                SidebarBrowserToolbarVisualPhase.Opening =>
                    animationsEnabled
                        ? SidebarBrowserToolbarTransitionAction.None
                        : SidebarBrowserToolbarTransitionAction.ShowImmediate,
                _ => SidebarBrowserToolbarTransitionAction.None
            };
        }

        return currentPhase switch
        {
            SidebarBrowserToolbarVisualPhase.Closed => SidebarBrowserToolbarTransitionAction.None,
            SidebarBrowserToolbarVisualPhase.Closing =>
                hideImmediately || !animationsEnabled
                    ? SidebarBrowserToolbarTransitionAction.HideImmediate
                    : SidebarBrowserToolbarTransitionAction.None,
            _ => hideImmediately || !animationsEnabled
                ? SidebarBrowserToolbarTransitionAction.HideImmediate
                : SidebarBrowserToolbarTransitionAction.AnimateClose
        };
    }

    public static bool ShouldShowInlineZoomLabel(double availableRowWidthDip)
        => double.IsFinite(availableRowWidthDip) && availableRowWidthDip >= InlineZoomLabelMinimumRowWidthDip;

    public static bool ShouldShowInlineViewModeLabel(double availableRowWidthDip)
        => double.IsFinite(availableRowWidthDip) && availableRowWidthDip >= InlineViewModeLabelMinimumRowWidthDip;

    public static SidebarBrowserViewModeCheckedState GetViewModeCheckedStates(bool useMobileUserAgent)
        => new(IsDesktopChecked: !useMobileUserAgent, IsMobileChecked: useMobileUserAgent);

    public static bool ShouldApplyUserAgentChange(bool currentUseMobileUserAgent, bool requestedUseMobileUserAgent)
        => currentUseMobileUserAgent != requestedUseMobileUserAgent;

    public static string? ResolveUserAgentToApply(
        bool useMobileUserAgent,
        string mobileUserAgent,
        string? capturedDefaultUserAgent)
    {
        if (useMobileUserAgent) return mobileUserAgent;
        return string.IsNullOrWhiteSpace(capturedDefaultUserAgent) ? null : capturedDefaultUserAgent;
    }

    public static SidebarBrowserAddressEscapeAction ResolveAddressEscapeAction(
        bool isSuggestionListOpen,
        bool isToolbarOpen)
    {
        if (isSuggestionListOpen) return SidebarBrowserAddressEscapeAction.CloseSuggestionList;
        return isToolbarOpen
            ? SidebarBrowserAddressEscapeAction.CollapseToolbar
            : SidebarBrowserAddressEscapeAction.None;
    }

    private TimeSpan? _dwellDeadline;
    private TimeSpan? _collapseDeadline;
    private bool? _manualVisibility;
    private bool _keyboardFocusSuppressedByPointer;

    public bool ShouldRetainKeyboardFocus(bool isPlatformKeyboardFocus, bool receivedKeyboardInput = false)
        => !_keyboardFocusSuppressedByPointer && (isPlatformKeyboardFocus || receivedKeyboardInput);

    public bool IsExpanded { get; private set; } = true;
    public bool IsDwellPending => _dwellDeadline.HasValue;

    public void OnPointerInteraction(bool releaseManualReveal)
    {
        _keyboardFocusSuppressedByPointer = true;
        if (releaseManualReveal && _manualVisibility == true)
            _manualVisibility = null;
    }

    public void OnKeyboardInteraction() => _keyboardFocusSuppressedByPointer = false;

    public void SetManualVisibility(bool visible) => _manualVisibility = visible;

    public void ClearManualDismissal()
    {
        if (_manualVisibility == false) _manualVisibility = null;
    }

    public void ResetManualVisibility() => _manualVisibility = null;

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
        if (_manualVisibility is bool visible)
        {
            _dwellDeadline = null;
            _collapseDeadline = null;
            return IsExpanded = visible;
        }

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
