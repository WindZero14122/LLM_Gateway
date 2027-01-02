namespace LLMGateway.App;

internal readonly record struct SidebarFilesHeaderPresentation(
    string Title,
    string Subtitle,
    bool ShowSubtitle,
    bool ShowBackButton);

internal readonly record struct SidebarFilesPreviewActionLayout(
    bool InlineOpen,
    bool InlineReveal,
    bool InlineCopyPath,
    bool InlineCopyContent,
    bool ShowOverflowButton);

internal readonly record struct SidebarFilesToolbarSignals(
    bool IsPointerOnTrigger,
    bool IsPointerInToolbar,
    bool IsToolbarFocused,
    bool IsFlyoutOpen,
    bool IsElementSelectionActive)
{
    public bool RequiresExpandedToolbar
        => IsToolbarFocused || IsFlyoutOpen || IsElementSelectionActive;
}

internal static class SidebarFilesHeaderState
{
    internal const double NarrowPreviewActionsMaxWidthDip = 380.0;
    internal const double CompactSelectionBarMaxWidthDip = 230.0;

    internal static SidebarFilesHeaderPresentation ResolveHeader(
        bool isPreviewVisible,
        string? projectName,
        string? activeRootPath,
        string? previewFileName,
        string? previewRelativePath)
    {
        if (isPreviewVisible && !string.IsNullOrWhiteSpace(previewFileName))
        {
            var title = previewFileName.Trim();
            var subtitle = ResolveParentDirectory(previewRelativePath);
            return new SidebarFilesHeaderPresentation(
                Title: title,
                Subtitle: subtitle,
                ShowSubtitle: !string.IsNullOrWhiteSpace(subtitle),
                ShowBackButton: true);
        }

        if (string.IsNullOrWhiteSpace(projectName))
        {
            return new SidebarFilesHeaderPresentation(
                Title: "未绑定项目",
                Subtitle: "请在主窗口“项目”页绑定项目",
                ShowSubtitle: true,
                ShowBackButton: false);
        }

        var normalizedProject = projectName.Trim();
        var subtitleText = string.IsNullOrWhiteSpace(activeRootPath)
            ? "未绑定本地文件夹"
            : activeRootPath.Trim();

        return new SidebarFilesHeaderPresentation(
            Title: normalizedProject,
            Subtitle: subtitleText,
            ShowSubtitle: true,
            ShowBackButton: false);
    }

    internal static SidebarFilesPreviewActionLayout ResolvePreviewActionLayout(
        double availableWidthDip,
        bool canCopyContent)
    {
        var narrow = double.IsFinite(availableWidthDip) &&
                     availableWidthDip > 0 &&
                     availableWidthDip < NarrowPreviewActionsMaxWidthDip;

        if (narrow)
        {
            return new SidebarFilesPreviewActionLayout(
                InlineOpen: true,
                InlineReveal: true,
                InlineCopyPath: false,
                InlineCopyContent: false,
                ShowOverflowButton: true);
        }

        return new SidebarFilesPreviewActionLayout(
            InlineOpen: true,
            InlineReveal: true,
            InlineCopyPath: true,
            InlineCopyContent: canCopyContent,
            ShowOverflowButton: false);
    }

    private static string ResolveParentDirectory(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return string.Empty;

        var normalized = relativePath.Trim().Replace('\\', '/').Trim('/');
        var lastSlash = normalized.LastIndexOf('/');
        if (lastSlash <= 0)
            return string.Empty;

        return normalized[..lastSlash];
    }
}

internal sealed class SidebarFilesToolbarState
{
    public static readonly TimeSpan DefaultDwellDelay = SidebarBrowserToolbarState.DefaultDwellDelay;
    public static readonly TimeSpan DefaultCollapseDelay = SidebarBrowserToolbarState.DefaultCollapseDelay;
    public static readonly TimeSpan ExitGuardMargin = SidebarBrowserToolbarState.ExitGuardMargin;

    private TimeSpan? _dwellDeadline;
    private TimeSpan? _collapseDeadline;
    private bool? _manualVisibility;

    public bool IsExpanded { get; private set; }
    public bool IsDwellPending => _dwellDeadline.HasValue;

    public static bool IsLogicallyOpen(SidebarBrowserToolbarVisualPhase phase)
        => SidebarBrowserToolbarState.IsLogicallyOpen(phase);

    public static SidebarBrowserToolbarTransitionAction ResolveTransitionAction(
        SidebarBrowserToolbarVisualPhase currentPhase,
        bool shouldBeOpen,
        bool hideImmediately,
        bool animationsEnabled)
        => SidebarBrowserToolbarState.ResolveTransitionAction(currentPhase, shouldBeOpen, hideImmediately, animationsEnabled);

    public void SetManualVisibility(bool visible) => _manualVisibility = visible;

    public void ClearManualDismissal()
    {
        if (_manualVisibility == false)
            _manualVisibility = null;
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

    public bool Update(SidebarFilesToolbarSignals signals, TimeSpan now, bool collapseImmediately = false)
    {
        if (signals.IsElementSelectionActive)
        {
            _dwellDeadline = null;
            _collapseDeadline = null;
            if (IsExpanded)
                return true;
        }

        if (_manualVisibility is bool visible)
        {
            _dwellDeadline = null;
            _collapseDeadline = null;
            IsExpanded = visible;
            return IsExpanded;
        }

        if (signals.RequiresExpandedToolbar)
        {
            _dwellDeadline = null;
            _collapseDeadline = null;
            IsExpanded = true;
            return true;
        }

        if (signals.IsPointerInToolbar && IsExpanded)
        {
            _dwellDeadline = null;
            _collapseDeadline = null;
            return true;
        }

        if (signals.IsPointerOnTrigger)
        {
            if (IsExpanded)
            {
                _dwellDeadline = null;
                _collapseDeadline = null;
                return true;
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

public enum SidebarFilesShortcutAction
{
    None,
    RevealToolbar,
    Escape,
    NavigateBack,
    Refresh,
    NewFile,
    NewFolder,
    SelectAll,
    Cut,
    Copy,
    Paste,
    Duplicate,
    CopyFullPath,
    CopyRelativePath,
    Rename,
    Delete,
    PermanentDelete,
    FileInfo,
    OpenOrInvoke,
    ExpandOrFocusFirstChild,
    CollapseOrFocusParent,
    FocusParentDirectory,
    FocusTree
}

public static class SidebarFilesShortcuts
{
    private const int KeyBack = 8;
    private const int KeyEnter = 13;
    private const int KeyEscape = 27;
    private const int KeyLeft = 37;
    private const int KeyUp = 38;
    private const int KeyRight = 39;
    private const int KeyDown = 40;
    private const int KeyDelete = 46;
    private const int KeyA = 65;
    private const int KeyC = 67;
    private const int KeyD = 68;
    private const int KeyM = 77;
    private const int KeyN = 78;
    private const int KeyV = 86;
    private const int KeyX = 88;
    private const int KeyZ = 90;
    private const int KeyF2 = 113;
    private const int KeyF5 = 116;
    private const int KeyF6 = 117;

    public static SidebarFilesShortcutAction Resolve(
        int virtualKeyCode,
        bool ctrl,
        bool shift,
        bool alt,
        bool hasActiveRoot,
        bool isPreviewVisible,
        bool isToolbarOpen,
        bool isFocusInToolbar,
        bool isFocusInTree,
        int selectedCount,
        bool hasRows)
    {
        if (ctrl && shift && virtualKeyCode == KeyZ)
            return SidebarFilesShortcutAction.None;

        if (!ctrl && !shift && !alt && virtualKeyCode == KeyF6)
            return SidebarFilesShortcutAction.RevealToolbar;
        if (!ctrl && !shift && alt && virtualKeyCode == KeyM)
            return SidebarFilesShortcutAction.RevealToolbar;
        if (!ctrl && !shift && !alt && virtualKeyCode == KeyEscape)
            return SidebarFilesShortcutAction.Escape;

        if (isFocusInToolbar)
            return SidebarFilesShortcutAction.None;

        if (isPreviewVisible)
        {
            if (!ctrl && !shift && alt && virtualKeyCode == KeyLeft)
                return SidebarFilesShortcutAction.NavigateBack;
            if (!ctrl && !shift && !alt && virtualKeyCode == KeyBack)
                return SidebarFilesShortcutAction.NavigateBack;
            return SidebarFilesShortcutAction.None;
        }

        if (!hasActiveRoot)
            return SidebarFilesShortcutAction.None;

        if (ctrl && !alt)
        {
            if (shift)
            {
                return virtualKeyCode switch
                {
                    KeyN => SidebarFilesShortcutAction.NewFolder,
                    KeyC when selectedCount > 0 => SidebarFilesShortcutAction.CopyFullPath,
                    _ => SidebarFilesShortcutAction.None
                };
            }

            return virtualKeyCode switch
            {
                KeyN => SidebarFilesShortcutAction.NewFile,
                KeyV => SidebarFilesShortcutAction.Paste,
                KeyA when hasRows => SidebarFilesShortcutAction.SelectAll,
                KeyX when selectedCount > 0 => SidebarFilesShortcutAction.Cut,
                KeyC when selectedCount > 0 => SidebarFilesShortcutAction.Copy,
                KeyD when selectedCount > 0 => SidebarFilesShortcutAction.Duplicate,
                _ => SidebarFilesShortcutAction.None
            };
        }

        if (ctrl && alt && !shift && virtualKeyCode == KeyC && selectedCount > 0)
            return SidebarFilesShortcutAction.CopyRelativePath;

        if (alt && !ctrl && !shift && virtualKeyCode == KeyEnter && selectedCount == 1)
            return SidebarFilesShortcutAction.FileInfo;

        if (shift && !ctrl && !alt && virtualKeyCode == KeyDelete && selectedCount > 0)
            return SidebarFilesShortcutAction.PermanentDelete;

        if (ctrl || shift || alt)
            return SidebarFilesShortcutAction.None;

        return virtualKeyCode switch
        {
            KeyF5 => SidebarFilesShortcutAction.Refresh,
            KeyF2 when selectedCount > 0 => SidebarFilesShortcutAction.Rename,
            KeyDelete when selectedCount > 0 => SidebarFilesShortcutAction.Delete,
            KeyEnter when isFocusInTree && selectedCount == 1 => SidebarFilesShortcutAction.OpenOrInvoke,
            KeyRight when isFocusInTree && selectedCount == 1 => SidebarFilesShortcutAction.ExpandOrFocusFirstChild,
            KeyLeft when isFocusInTree && selectedCount == 1 => SidebarFilesShortcutAction.CollapseOrFocusParent,
            KeyBack when isFocusInTree && selectedCount >= 1 => SidebarFilesShortcutAction.FocusParentDirectory,
            KeyUp or KeyDown when !isFocusInTree && hasRows => SidebarFilesShortcutAction.FocusTree,
            _ => SidebarFilesShortcutAction.None
        };
    }
}
