using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.App;

public sealed record SidebarWindowBounds
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Locked { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DpiScale { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsMaximized { get; init; }
}

public enum SidebarResizeResult
{
    Applied,
    PersistedWithoutLiveWindow,
    Locked
}

// Both borders use local, normalized brush coordinates. The light is anchored
// to the upper left of the combined header + flyout, even after a remeasure.
internal readonly record struct SidebarJoinMetrics(double HeaderRadiusY, double PanelOriginY, double PanelRadiusY)
{
    internal static SidebarJoinMetrics? Measure(double headerHeight, double panelHeight, double relativeRadius)
    {
        if (!(headerHeight > 0 && panelHeight > 0) || !double.IsFinite(headerHeight + panelHeight))
            return null;

        var radius = relativeRadius * (headerHeight + panelHeight);
        return new(radius / headerHeight, -headerHeight / panelHeight, radius / panelHeight);
    }
}

public static class SidebarWindowLayout
{
    public const string MinimumWidthSettingKey = "Inspiration.MinimumWidthDip";
    public const int MinimumWidthDip = 352;
    public const int MinimumAllowedWidthDip = 100;
    public const int MinimumHeightDip = 480;
    public const int MaximumWidthDip = 3840;
    public const int MaximumHeightDip = 2160;

    public static int NormalizeMinimumWidth(double widthDip)
        => double.IsFinite(widthDip)
            ? (int)Math.Clamp(Math.Round(widthDip), MinimumAllowedWidthDip, MaximumWidthDip)
            : MinimumWidthDip;

    public static int ParseMinimumWidth(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var widthDip)
            ? NormalizeMinimumWidth(widthDip)
            : MinimumWidthDip;

    public static int GetMinimumWidthPixels(int minimumWidthDip, double scale, int workAreaWidth = int.MaxValue)
        => (int)Math.Min(Math.Ceiling(NormalizeMinimumWidth(minimumWidthDip) * scale), workAreaWidth);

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

    public static (int Width, int Height) ScaleAndClampSize(
        double widthDip, double heightDip, double scale, int minimumWidthDip = MinimumWidthDip)
    {
        if (!double.IsFinite(widthDip) || !double.IsFinite(heightDip) || !double.IsFinite(scale) || scale <= 0)
            throw new ArgumentOutOfRangeException(nameof(widthDip), "侧边栏尺寸和缩放比例必须是有效正数。");

        var minimumWidth = GetMinimumWidthPixels(minimumWidthDip, scale);
        var minimumHeight = (int)Math.Ceiling(MinimumHeightDip * scale);
        var maximumWidth = Math.Max(minimumWidth, (int)Math.Floor(MaximumWidthDip * scale));
        var maximumHeight = Math.Max(minimumHeight, (int)Math.Floor(MaximumHeightDip * scale));
        return (
            (int)Math.Clamp(Math.Round(widthDip * scale), minimumWidth, maximumWidth),
            (int)Math.Clamp(Math.Round(heightDip * scale), minimumHeight, maximumHeight));
    }

    public static (int Width, int Height) ClampSize(int width, int height, int workAreaWidth, int workAreaHeight)
        => ClampSize(width, height, workAreaWidth, workAreaHeight, 1.0);

    public static (int Width, int Height) ClampSize(
        int width,
        int height,
        int workAreaWidth,
        int workAreaHeight,
        double dpiScale = 1.0,
        int minimumWidthDip = MinimumWidthDip)
    {
        if (workAreaWidth <= 0 || workAreaHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(workAreaWidth), "工作区尺寸必须为正数。");
        if (!double.IsFinite(dpiScale) || dpiScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(dpiScale), "DPI 缩放比例必须为有效正数。");

        var minimumWidth = GetMinimumWidthPixels(minimumWidthDip, dpiScale, workAreaWidth);
        var minimumHeight = (int)Math.Min(Math.Ceiling(MinimumHeightDip * dpiScale), workAreaHeight);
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
        => ClampBounds(x, y, width, height, workX, workY, workWidth, workHeight, 1.0);

    public static (int X, int Y, int Width, int Height) ClampBounds(
        int x,
        int y,
        int width,
        int height,
        int workX,
        int workY,
        int workWidth,
        int workHeight,
        double dpiScale = 1.0,
        int horizontalFrameInset = 0,
        int bottomFrameInset = 0,
        int minimumWidthDip = MinimumWidthDip)
    {
        var (clampedWidth, clampedHeight) = ClampSize(width, height, workWidth, workHeight, dpiScale, minimumWidthDip);
        var horizontalInset = Math.Max(0, horizontalFrameInset);
        var bottomInset = Math.Max(0, bottomFrameInset);
        var minimumX = (long)workX - horizontalInset;
        var maximumX = Math.Max(minimumX, (long)workX + workWidth - clampedWidth + horizontalInset);
        var minimumY = (long)workY;
        var maximumY = Math.Max(minimumY, (long)workY + workHeight - clampedHeight + bottomInset);
        return (
            ClampCoordinate(x, minimumX, maximumX),
            ClampCoordinate(y, minimumY, maximumY),
            clampedWidth,
            clampedHeight);
    }

    public static bool ShouldCaptureLiveBounds(bool isVisible, bool isMinimized, bool isMaximized)
        => isVisible && !isMinimized && !isMaximized;

    public static SidebarWindowBounds ResolveSnapshotForPersistence(
        SidebarWindowBounds committed,
        bool isVisible,
        bool isMinimized,
        bool isMaximized,
        int liveX,
        int liveY,
        int liveWidth,
        int liveHeight,
        double? liveDpiScale,
        bool locked)
        => ResolveSnapshotForPersistence(
            committed,
            isVisible,
            isMinimized,
            isMaximized,
            liveX,
            liveY,
            liveWidth,
            liveHeight,
            liveDpiScale,
            locked,
            normalBounds: null);

    public static SidebarWindowBounds ResolveSnapshotForPersistence(
        SidebarWindowBounds committed,
        bool isVisible,
        bool isMinimized,
        bool isMaximized,
        int liveX,
        int liveY,
        int liveWidth,
        int liveHeight,
        double? liveDpiScale,
        bool locked,
        (int X, int Y, int Width, int Height)? normalBounds)
    {
        if (!isVisible || isMinimized)
            return committed with { Locked = locked };

        var dpiScale = IsValidDpiScale(liveDpiScale) ? liveDpiScale : committed.DpiScale;
        if (isMaximized)
        {
            if (normalBounds is { Width: > 0, Height: > 0 } normal)
            {
                return committed with
                {
                    X = normal.X,
                    Y = normal.Y,
                    Width = normal.Width,
                    Height = normal.Height,
                    DpiScale = dpiScale,
                    IsMaximized = true,
                    Locked = locked
                };
            }

            return committed with { IsMaximized = true, Locked = locked };
        }

        if (liveWidth <= 0 || liveHeight <= 0)
            return committed with { DpiScale = dpiScale, IsMaximized = false, Locked = locked };

        return committed with
        {
            X = liveX,
            Y = liveY,
            Width = liveWidth,
            Height = liveHeight,
            DpiScale = dpiScale,
            IsMaximized = false,
            Locked = locked
        };
    }

    private static bool IsValidDpiScale(double? dpiScale)
        => dpiScale.HasValue && double.IsFinite(dpiScale.Value) && dpiScale.Value > 0;

    private static int ClampCoordinate(int value, long minimum, long maximum)
    {
        var clamped = Math.Clamp((long)value, minimum, maximum);
        return (int)Math.Clamp(clamped, int.MinValue, int.MaxValue);
    }
}
