using System.Drawing;
using LLMGateway.App;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace LLMGateway.WindowIconSmoke;

public partial class App : Application
{
    public App() => InitializeComponent();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint dc, int x, int y, nint icon,
        int width, int height, uint step, nint brush, uint flags);
    [DllImport("user32.dll")] private static extern nint CopyIcon(nint icon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var report = new List<string>();
        var exitCode = 0;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            foreach (var size in new[] { 16, 20, 24, 32, 40, 48, 64, 128 })
            {
                using var icon = new Icon(path, size, size);
                report.Add("file " + Describe(icon));
            }
            foreach (var sidebar in new[] { false, true })
            {
                var window = new Window { ExtendsContentIntoTitleBar = true };
                if (sidebar) window.AppWindow.SetPresenter(Microsoft.UI.Windowing.OverlappedPresenter.Create());
                var hwnd = WindowNative.GetWindowHandle(window);
                var dpi = GetDpiForWindow(hwnd);
                report.Add($"sidebar={sidebar}, dpi={dpi}");
                GatewayWindowIcon.Attach(window);
                var handles = new HashSet<nint>();
                foreach (var type in new[] { 0, 1, 2 })
                {
                    var handle = SendMessage(hwnd, 0x007F, type, (nint)dpi);
                    if (handle == 0) throw new InvalidOperationException($"Missing icon {type}.");
                    handles.Add(handle);
                    using var icon = Icon.FromHandle(handle);
                    report.Add($"type={type} " + Describe(icon));
                    var expected = GetSystemMetricsForDpi(type == 1 ? 11 : 49, dpi);
                    if (icon.Width != expected || icon.Height != expected)
                        throw new InvalidOperationException($"Expected {expected}px for {type}.");
                    VerifyNativeDrawing(handle, expected);
                }
                window.Close();
                foreach (var handle in handles)
                {
                    var copy = CopyIcon(handle);
                    if (copy == 0) continue;
                    DestroyIcon(copy);
                    throw new InvalidOperationException("Window icon still allocated after close.");
                }
                report.Add("Released window icons.");
            }
        }
        catch (Exception error)
        {
            report.Add(error.ToString());
            exitCode = 1;
        }
        File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "icon-result.txt"), report);
        Environment.Exit(exitCode);
    }

    private static void VerifyNativeDrawing(nint handle, int size)
    {
        using var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Magenta);
            var dc = graphics.GetHdc();
            try
            {
                if (!DrawIconEx(dc, 0, 0, handle, size, size, 0, 0, 3))
                    throw new InvalidOperationException("DrawIconEx failed.");
            }
            finally { graphics.ReleaseHdc(dc); }
        }
        if (bitmap.GetPixel(0, 0).ToArgb() != Color.Magenta.ToArgb() ||
            bitmap.GetPixel(size / 2, size / 2).ToArgb() == Color.Magenta.ToArgb())
            throw new InvalidOperationException("Expected transparent corners and visible artwork.");
    }

    private static string Describe(Icon icon)
    {
        using var bitmap = icon.ToBitmap();
        var left = bitmap.Width;
        var right = -1;
        var top = bitmap.Height;
        var bottom = -1;
        var whites = 0;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var p = bitmap.GetPixel(x, y);
            if (p.A < 128) continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);
            if (p.R >= 225 && p.G >= 225 && p.B >= 225) whites++;
        }
        if (whites > 0 || bitmap.GetPixel(0, 0).A != 0 || right - left + 1 < bitmap.Width * 0.85 ||
            bottom - top + 1 < bitmap.Height * 0.85)
            throw new InvalidOperationException("White matte or excessive padding.");
        return $"{bitmap.Width}x{bitmap.Height}: alpha>=128 [{left},{top}..{right},{bottom}] whites={whites}, corner={bitmap.GetPixel(0, 0).A}";
    }
}
