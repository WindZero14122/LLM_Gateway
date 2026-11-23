using System.Text.Json;

namespace LLMGateway.App;

public sealed record SidebarWindowBounds
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Locked { get; init; }
}

public enum SidebarResizeResult
{
    Applied,
    PersistedWithoutLiveWindow,
    Locked
}

public static class SidebarWindowLayout
{
    public const int MinimumWidthDip = 320;
    public const int MinimumHeightDip = 480;
    public const int MaximumWidthDip = 3840;
    public const int MaximumHeightDip = 2160;

    public static SidebarWindowBounds? ParseBounds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var bounds = JsonSerializer.Deserialize<SidebarWindowBounds>(json);
            return bounds is { Width: > 0, Height: > 0 } ? bounds : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string SerializeBounds(SidebarWindowBounds bounds)
        => JsonSerializer.Serialize(bounds);

    public static SidebarWindowBounds ApplyResize(
        SidebarWindowBounds bounds,
        int width,
        int height,
        bool markUnlocked = true)
        => bounds with
        {
            Width = width,
            Height = height,
            Locked = markUnlocked ? false : bounds.Locked
        };

    public static SidebarWindowBounds SetLocked(SidebarWindowBounds bounds, bool locked)
        => bounds with { Locked = locked };

    public static bool ReportsSizeApplied(SidebarResizeResult result)
        => result == SidebarResizeResult.Applied;

    public static string GetLockToolTip(bool locked)
        => locked ? "侧边栏布局已锁定；再次点击可解除" : "锁定侧边栏位置和尺寸";

    public static string GetLockAutomationName(bool locked)
        => locked ? "锁定布局，已锁定；再次点击可解除" : "锁定布局";

    public static bool ShouldBlockGeometryMessage(bool locked, int windowMessage)
        => locked && windowMessage == SidebarWindowGeometryGuard.WindowPosChanging;

    public static bool ShouldBlockSystemCommand(bool locked, long command)
        => locked && SidebarWindowGeometryGuard.ShouldBlockSystemCommand(command);

    public static (int Width, int Height) ScaleAndClampSize(double widthDip, double heightDip, double scale)
    {
        if (!double.IsFinite(widthDip) || !double.IsFinite(heightDip) || !double.IsFinite(scale) || scale <= 0)
            throw new ArgumentOutOfRangeException(nameof(widthDip), "侧边栏尺寸和缩放比例必须是有效正数。");

        var minimumWidth = (int)Math.Ceiling(MinimumWidthDip * scale);
        var minimumHeight = (int)Math.Ceiling(MinimumHeightDip * scale);
        var maximumWidth = Math.Max(minimumWidth, (int)Math.Floor(MaximumWidthDip * scale));
        var maximumHeight = Math.Max(minimumHeight, (int)Math.Floor(MaximumHeightDip * scale));
        return (
            (int)Math.Clamp(Math.Round(widthDip * scale), minimumWidth, maximumWidth),
            (int)Math.Clamp(Math.Round(heightDip * scale), minimumHeight, maximumHeight));
    }

    public static (int Width, int Height) ClampSize(int width, int height, int workAreaWidth, int workAreaHeight)
    {
        if (workAreaWidth <= 0 || workAreaHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(workAreaWidth), "工作区尺寸必须为正数。");

        var minimumWidth = Math.Min(MinimumWidthDip, workAreaWidth);
        var minimumHeight = Math.Min(MinimumHeightDip, workAreaHeight);
        return (
            Math.Clamp(width, minimumWidth, workAreaWidth),
            Math.Clamp(height, minimumHeight, workAreaHeight));
    }

    public static (int X, int Y, int Width, int Height) ClampBounds(
        int x,
        int y,
        int width,
        int height,
        int workX,
        int workY,
        int workWidth,
        int workHeight)
    {
        var (clampedWidth, clampedHeight) = ClampSize(width, height, workWidth, workHeight);
        return (
            Math.Clamp(x, workX, Math.Max(workX, workX + workWidth - clampedWidth)),
            Math.Clamp(y, workY, Math.Max(workY, workY + workHeight - clampedHeight)),
            clampedWidth,
            clampedHeight);
    }
}
