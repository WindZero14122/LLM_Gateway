namespace LLMGateway.App;

internal enum SidebarBrowserTabPickerAction
{
    None = 0,
    OpenTransient = 1,
    OpenStandard = 2,
    Close = 3
}

internal sealed class SidebarBrowserTabPickerController
{
    public const string QuickStartDisplayTitle = "\u5feb\u6377\u8d77\u59cb\u9875";
    public static readonly TimeSpan CloseGraceDelay = TimeSpan.FromMilliseconds(260);

    private TimeSpan? _closeDeadline;

    public bool IsOpen { get; private set; }
    public bool OpenedByHover { get; private set; }
    public bool IsPointerOnButton { get; private set; }
    public bool IsPointerInList { get; private set; }
    public bool IsKeyboardFocusedInList { get; private set; }
    public bool IsElementSelectionActive { get; private set; }
    public bool HasPendingClose => _closeDeadline.HasValue;
    public bool NeedsPointerReconciliation =>
        IsOpen && OpenedByHover && !IsKeyboardFocusedInList && !IsElementSelectionActive;

    public static string FormatCollapsedTabTitle(SidebarBrowserTab? activeTab)
    {
        if (activeTab is null || string.IsNullOrWhiteSpace(activeTab.Title))
            return QuickStartDisplayTitle;

        var trimmed = activeTab.Title.Trim();
        if (string.IsNullOrWhiteSpace(activeTab.Url) &&
            string.Equals(trimmed, "Quick Start", StringComparison.OrdinalIgnoreCase))
        {
            return QuickStartDisplayTitle;
        }

        return trimmed;
    }

    public static string FormatTabListTitle(SidebarBrowserTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return FormatCollapsedTabTitle(tab);
    }

    public static string FormatCollapsedAccessibleName(SidebarBrowserTab? activeTab, int tabCount)
    {
        var count = Math.Max(1, tabCount);
        return $"\u6d4f\u89c8\u5668\u6807\u7b7e\uff1a{FormatCollapsedTabTitle(activeTab)}\uff0c\u5171 {count} \u4e2a";
    }

    public SidebarBrowserTabPickerAction OnButtonPointerEntered(bool isMousePointer)
    {
        if (!isMousePointer)
            return SidebarBrowserTabPickerAction.None;

        IsPointerOnButton = true;
        _closeDeadline = null;
        if (IsOpen)
            return SidebarBrowserTabPickerAction.None;

        IsOpen = true;
        OpenedByHover = true;
        return SidebarBrowserTabPickerAction.OpenTransient;
    }

    public void OnButtonPointerExited(TimeSpan now)
    {
        IsPointerOnButton = false;
        ArmCloseIfTransient(now);
    }

    public void OnListPointerEntered()
    {
        IsPointerInList = true;
        _closeDeadline = null;
    }

    public void OnListPointerExited(TimeSpan now)
    {
        IsPointerInList = false;
        ArmCloseIfTransient(now);
    }

    public void ReconcilePointer(bool isOnButton, bool isInList, TimeSpan now)
    {
        if (!NeedsPointerReconciliation) return;
        IsPointerOnButton = isOnButton;
        IsPointerInList = isInList;
        if (IsPointerOnButton || IsPointerInList)
            _closeDeadline = null;
        else
            ArmCloseIfTransient(now);
    }

    public void OnListFocusChanged(bool focused, TimeSpan now)
    {
        IsKeyboardFocusedInList = focused;
        if (focused)
            _closeDeadline = null;
        else
            ArmCloseIfTransient(now);
    }

    public void OnElementSelectionChanged(bool active, TimeSpan now)
    {
        IsElementSelectionActive = active;
        if (active)
            _closeDeadline = null;
        else
            ArmCloseIfTransient(now);
    }

    public SidebarBrowserTabPickerAction OnButtonInvoked()
    {
        _closeDeadline = null;
        if (IsOpen && !OpenedByHover)
        {
            IsOpen = false;
            return SidebarBrowserTabPickerAction.Close;
        }

        IsOpen = true;
        OpenedByHover = false;
        return SidebarBrowserTabPickerAction.OpenStandard;
    }

    public bool ShouldCloseOnTick(TimeSpan now)
    {
        if (!IsOpen || !OpenedByHover || IsPointerOnButton || IsPointerInList || IsKeyboardFocusedInList || IsElementSelectionActive)
            return false;

        if (!_closeDeadline.HasValue || now < _closeDeadline.Value)
            return false;

        _closeDeadline = null;
        IsOpen = false;
        OpenedByHover = false;
        return true;
    }

    public void OnExternalDismissed()
    {
        _closeDeadline = null;
        IsOpen = false;
        OpenedByHover = false;
        IsPointerInList = false;
        IsKeyboardFocusedInList = false;
    }

    public void Reset()
    {
        _closeDeadline = null;
        IsOpen = false;
        OpenedByHover = false;
        IsPointerOnButton = false;
        IsPointerInList = false;
        IsKeyboardFocusedInList = false;
        IsElementSelectionActive = false;
    }

    private void ArmCloseIfTransient(TimeSpan now)
    {
        if (!IsOpen || !OpenedByHover || IsPointerOnButton || IsPointerInList || IsKeyboardFocusedInList || IsElementSelectionActive)
            return;

        _closeDeadline ??= now + CloseGraceDelay;
    }
}
