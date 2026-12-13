namespace LLMGateway.App;

internal enum ElementMarkerClickOutcome
{
    Ignored = 0,
    NoTarget = 1,
    CopiedAndExited = 2,
    CopyFailed = 3
}

internal readonly record struct ElementMarkerShortcutResult(bool Handled, bool Started);

internal static class ElementMarkerInteraction
{
    internal const int TriggerVirtualKeyCode = 0x5A;
    internal const string ShortcutLabel = "Ctrl+Shift+Z";
    internal const string Instructions = "悬停查看 · 滚轮切换父子控件 · 左键复制 · Esc 退出";
    internal const string NoTargetHint = "此处没有可标记的控件，请悬停到控件上左键点击 · Esc 退出";
    internal const string CopyFailedHint = "复制控件信息失败，请重试 · Esc 退出";
    internal const string SettingsDescription = "Ctrl+Shift+Z 开启标记，滚轮切换父子控件，左键复制所选控件信息，Esc 取消。";
    internal const string SettingsToolTip = "启用后可在应用窗口或弹窗中按 Ctrl+Shift+Z 进入界面元素标记模式，滚轮切换控件层级，点击后复制控件定位信息。";

    internal static bool IsLaunchShortcut(int virtualKeyCode, bool controlDown, bool shiftDown, bool altDown)
        => virtualKeyCode == TriggerVirtualKeyCode && controlDown && shiftDown && !altDown;
}

internal sealed class ElementMarkerSessionState
{
    internal bool IsActive { get; private set; }

    internal ElementMarkerShortcutResult OnLaunchShortcut(bool isEnabled)
    {
        if (!isEnabled)
            return new ElementMarkerShortcutResult(Handled: false, Started: false);

        if (IsActive)
            return new ElementMarkerShortcutResult(Handled: true, Started: false);

        IsActive = true;
        return new ElementMarkerShortcutResult(Handled: true, Started: true);
    }

    internal ElementMarkerClickOutcome OnPrimaryClick(bool hasValidTarget, Func<bool> tryCopy)
    {
        ArgumentNullException.ThrowIfNull(tryCopy);
        if (!IsActive)
            return ElementMarkerClickOutcome.Ignored;

        if (!hasValidTarget)
            return ElementMarkerClickOutcome.NoTarget;

        if (!tryCopy())
            return ElementMarkerClickOutcome.CopyFailed;

        IsActive = false;
        return ElementMarkerClickOutcome.CopiedAndExited;
    }

    internal bool OnEscape()
    {
        if (!IsActive)
            return false;

        IsActive = false;
        return true;
    }

    internal void Cancel() => IsActive = false;
}
