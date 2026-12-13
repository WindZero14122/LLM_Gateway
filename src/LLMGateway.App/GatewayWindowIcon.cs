using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace LLMGateway.App;

/// <summary>Give each top-level HWND its own DPI-sized shell icons, including the detached sidebar.</summary>
internal sealed class GatewayWindowIcon
{
    private const uint WmSetIcon = 0x0080, WmGetIcon = 0x007F;
    private const uint ImageIcon = 1, LoadFromFile = 0x0010;
    private const int Small = 0, Large = 1, SmCxSmallIcon = 49, SmCxIcon = 11;
    private readonly nint _hwnd;
    private readonly string _path;
    private uint _dpi;
    private nint _small;
    private nint _large;

    internal static void Attach(Window window)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (!File.Exists(path)) return;
        try
        {
            window.AppWindow.SetIcon(path);
        }
        catch (Exception)
        {
            // An unavailable icon must not prevent either window from opening.
            return;
        }

        // WinUI may supply one large raster for both requests. Keep its fallback if loading fails.
        var hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd != 0) _ = new GatewayWindowIcon(window.AppWindow, hwnd, path);
    }

    private GatewayWindowIcon(AppWindow window, nint hwnd, string path)
    {
        _hwnd = hwnd;
        _path = path;
        window.Destroying += OnDestroying;
        window.Changed += OnChanged;
        ApplyForDpi();
    }

    private void OnChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidVisibilityChange)
            ApplyForDpi();
    }

    private void ApplyForDpi()
    {
        var dpi = GetDpiForWindow(_hwnd);
        if (dpi == 0 || dpi == _dpi) return;
        _dpi = dpi;
        Replace(ref _large, Large, GetSystemMetricsForDpi(SmCxIcon, dpi));
        Replace(ref _small, Small, GetSystemMetricsForDpi(SmCxSmallIcon, dpi));
    }

    private void Replace(ref nint owned, int slot, int size)
    {
        if (size <= 0) return;
        var next = LoadImageW(0, _path, ImageIcon, size, size, LoadFromFile);
        if (next == 0) return;
        // WM_SETICON can return a framework-owned icon. Only release handles loaded here.
        var previous = owned;
        owned = next;
        SendMessageW(_hwnd, WmSetIcon, slot, next);
        if (previous != 0) DestroyIcon(previous);
    }

    private void OnDestroying(AppWindow sender, object args)
    {
        sender.Changed -= OnChanged;
        sender.Destroying -= OnDestroying;
        Release(ref _small, Small);
        Release(ref _large, Large);
    }

    private void Release(ref nint owned, int slot)
    {
        if (owned == 0) return;
        if (SendMessageW(_hwnd, WmGetIcon, slot, 0) == owned)
            SendMessageW(_hwnd, WmSetIcon, slot, 0);
        DestroyIcon(owned);
        owned = 0;
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadImageW(nint instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
