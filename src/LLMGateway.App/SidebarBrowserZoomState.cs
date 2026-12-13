using System.Globalization;

namespace LLMGateway.App;

internal enum SidebarBrowserZoomShortcutKind
{
    None = 0,
    ZoomIn = 1,
    ZoomOut = 2,
    Reset = 3
}

internal static class SidebarBrowserZoomState
{
    internal static double NormalizeZoom(double zoom)
    {
        if (!double.IsFinite(zoom))
            return 1.0;

        var clamped = Math.Clamp(
            zoom,
            SidebarBrowserSettings.MinimumZoomFactor,
            SidebarBrowserSettings.MaximumZoomFactor);
        return Math.Round(clamped, 2, MidpointRounding.AwayFromZero);
    }

    internal static int ToRoundedPercent(double zoom)
    {
        var normalized = NormalizeZoom(zoom);
        return (int)Math.Round(normalized * 100.0, MidpointRounding.AwayFromZero);
    }

    internal static string FormatZoomPercent(double zoom)
        => string.Create(CultureInfo.InvariantCulture, $"{ToRoundedPercent(zoom)}%");

    internal static string FormatZoomResetAccessibleName(double zoom)
    {
        var percentText = FormatZoomPercent(zoom);
        return string.Equals(percentText, "100%", StringComparison.Ordinal)
            ? "页面缩放：100%"
            : $"页面缩放：{percentText}，重置为 100%";
    }

    internal static bool AreEquivalentZoomFactors(double left, double right)
        => Math.Abs(NormalizeZoom(left) - NormalizeZoom(right)) < 0.005;

    internal static SidebarBrowserZoomShortcutKind ResolveShortcut(int virtualKeyCode, bool ctrl, bool alt)
    {
        if (!ctrl || alt)
            return SidebarBrowserZoomShortcutKind.None;

        return virtualKeyCode switch
        {
            187 or 107 => SidebarBrowserZoomShortcutKind.ZoomIn,   // OemPlus (= / +), Numpad +
            189 or 109 => SidebarBrowserZoomShortcutKind.ZoomOut,  // OemMinus (-), Numpad -
            48 or 96 => SidebarBrowserZoomShortcutKind.Reset,      // 0, Numpad 0
            _ => SidebarBrowserZoomShortcutKind.None
        };
    }
}
