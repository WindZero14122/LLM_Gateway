using System.Runtime.InteropServices;

namespace LLMGateway.App;

/// <summary>
/// Keeps a WinUI desktop window's HWND geometry stable while layout lock is
/// active. Presenter flags stop normal resize handles, but do not stop all
/// Win32 move/size messages, including accessibility tools and other processes.
/// </summary>
public sealed class SidebarWindowGeometryGuard : IDisposable
{
    internal const int WindowPosChanging = 0x0046;
    internal const int WindowPosChanged = 0x0047;
    internal const int Move = 0x0003;
    internal const int Size = 0x0005;
    internal const int SysCommand = 0x0112;
    internal const int SysCommandEnd = 0x0216;

    private const int SysCommandSize = 0xF000;
    private const int SysCommandMove = 0xF010;
    private const int SysCommandMaximize = 0xF030;
    private const int SysCommandMaximize2 = 0xF032;

    private const int WindowPositionNoMove = 0x0002;
    private const int WindowPositionNoSize = 0x0001;
    private const int SubclassId = 0x5342; // "SB"

    private readonly IntPtr _windowHandle;
    private readonly SubclassProc _subclassProc;
    private readonly IntPtr _subclassProcPointer;
    private bool _locked;
    private bool _disposed;

    public SidebarWindowGeometryGuard(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
            throw new ArgumentException("A window handle is required.", nameof(windowHandle));

        _windowHandle = windowHandle;
        _subclassProc = WindowProc;
        _subclassProcPointer = Marshal.GetFunctionPointerForDelegate(_subclassProc);
        if (!SetWindowSubclass(windowHandle, _subclassProcPointer, new UIntPtr(SubclassId), UIntPtr.Zero))
            throw new InvalidOperationException("无法挂钩侧边栏窗口位置消息。");
    }

    public bool IsLocked
    {
        get => _locked;
        set => _locked = value;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveWindowSubclass(_windowHandle, _subclassProcPointer, new UIntPtr(SubclassId));
        GC.KeepAlive(_subclassProc);
    }

    private IntPtr WindowProc(
        IntPtr hWnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr refData)
    {
        if (_locked && message == WindowPosChanging && lParam != IntPtr.Zero)
        {
            var position = Marshal.PtrToStructure<WindowPosition>(lParam);
            PreserveWindowPosition(ref position);
            Marshal.StructureToPtr(position, lParam, fDeleteOld: false);
        }

        if (_locked && message == SysCommand && ShouldBlockSystemCommand(wParam.ToInt64()))
            return IntPtr.Zero;

        return DefSubclassProc(hWnd, message, wParam, lParam);
    }

    internal static bool IsGeometryMessage(int message)
        => message is WindowPosChanging or WindowPosChanged or Move or Size or SysCommand or SysCommandEnd;

    internal static bool ShouldBlockSystemCommand(long command)
        => (command & 0xFFF0) is
            SysCommandSize or
            SysCommandMove or
            SysCommandMaximize or
            SysCommandMaximize2;

    internal static void PreserveWindowPosition(ref WindowPosition position)
    {
        position.Flags |= WindowPositionNoMove | WindowPositionNoSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowPosition
    {
        public IntPtr Handle;
        public IntPtr InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int Flags;
    }

    private delegate IntPtr SubclassProc(
        IntPtr hWnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr refData);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd,
        IntPtr subclassProc,
        UIntPtr subclassId,
        UIntPtr refData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd,
        IntPtr subclassProc,
        UIntPtr subclassId);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);
}
