using System.Runtime.InteropServices;

namespace LLMGateway.App;

/// <summary>
/// Minimal Win32 system tray icon for the WinUI app: close hides to tray, the
/// tray context menu offers Open / Start-Stop Gateway / Exit.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WmTrayIcon = 0x8000 + 100; // WM_USER + 100
    private const int WmQuotaResetNotification = 0x8000 + 101;
    private const int NifMessage = 0x00000001;
    private const int NifIcon = 0x00000002;
    private const int NifTip = 0x00000004;
    private const int NifInfo = 0x00000010;
    private const int NiifInfo = 0x00000001;
    private const int NiifRespectQuietTime = 0x00000080;
    private const int NimAdd = 0x00000000;
    private const int NimModify = 0x00000001;
    private const int NimDelete = 0x00000002;
    private const int NimSetVersion = 0x00000004;
    private const int NotifyIconVersion3 = 3;
    private const int NotifyIconVersion4 = 4;
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = NinSelect | 0x0001;
    private const int WmContextMenu = 0x007B;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDoubleClick = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmMButtonUp = 0x0208;
    private const int WmClose = 0x0010;
    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmReturnCmd = 0x0100;

    private const uint CmdOpen = 1;
    private const uint CmdToggleGateway = 2;
    private const uint CmdExit = 3;
    private const uint CmdOpenInspiration = 4;

    private readonly IntPtr _hWnd;
    private readonly GCHandle _ownerHandle;
    private readonly SubclassProc _subclassDelegate;
    private readonly uint _taskbarCreatedMessage;
    private readonly Action _onUnavailable;
    private NotifyIconData _data;
    private bool _registered;
    private bool _disposed;
    private int _pendingQuotaResetCount;
    private long _lastOpenTick;

    public TrayIcon(IntPtr windowHandle, IntPtr icon, string tooltip, Action onOpen, Action onInspiration, Action onExit, Func<bool> isGatewayRunning, Func<Task> startGateway, Func<Task> stopGateway, Func<bool> hideWindow, Action? onUnavailable = null)
    {
        _hWnd = windowHandle;
        _onUnavailable = onUnavailable ?? onOpen;
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        _data = new NotifyIconData
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = windowHandle,
            uID = 1001,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayIcon,
            hIcon = icon,
            szTip = tooltip
        };

        var callbacks = new TrayCallbacks(onOpen, onInspiration, onExit, isGatewayRunning, startGateway, stopGateway, hideWindow);
        _ownerHandle = GCHandle.Alloc(callbacks, GCHandleType.Normal);
        _subclassDelegate = TrayWndProc;
        if (!SetWindowSubclass(windowHandle, Marshal.GetFunctionPointerForDelegate(_subclassDelegate), new UIntPtr(1), (UIntPtr)GCHandle.ToIntPtr(_ownerHandle)))
        {
            _ownerHandle.Free();
            throw new InvalidOperationException("无法挂钩托盘消息窗口。");
        }

        if (!TryRegisterIcon())
        {
            RemoveWindowSubclass(_hWnd, Marshal.GetFunctionPointerForDelegate(_subclassDelegate), new UIntPtr(1));
            _ownerHandle.Free();
            throw new InvalidOperationException("无法创建系统托盘图标。");
        }
    }

    public bool IsAvailable => !_disposed && _registered;

    internal void QueueQuotaResetNotification(int windowCount)
    {
        Interlocked.Exchange(ref _pendingQuotaResetCount, windowCount);
        PostMessage(_hWnd, WmQuotaResetNotification, IntPtr.Zero, IntPtr.Zero);
    }

    private void ShowPendingQuotaResetNotification()
    {
        var count = Interlocked.Exchange(ref _pendingQuotaResetCount, 0);
        if (count <= 0 || !IsAvailable || !Program.QuotaResetNotificationsEnabled) return;

        // Use a copy: subsequent tooltip changes and Explorer recovery must not resend the notification.
        var data = _data;
        data.uFlags = NifInfo;
        data.szInfoTitle = "OpenAI 额度重置提醒";
        data.szInfo = count == 1
            ? "一个 Codex 额度时段已到重置时间。"
            : $"{count} 个 Codex 额度时段已到重置时间。";
        data.dwInfoFlags = NiifInfo | NiifRespectQuietTime;
        Shell_NotifyIcon(NimModify, ref data);
    }

    private bool TryRegisterIcon()
    {
        _registered = Shell_NotifyIcon(NimAdd, ref _data) || Shell_NotifyIcon(NimModify, ref _data);
        if (!_registered) return false;

        // Version 4 changes the callback lParam to pack the icon ID and mouse
        // notification. Prefer it for modern Explorer, but fall back to version
        // 3 when the shell rejects it so the legacy WM_* values stay reliable.
        _data.uTimeoutOrVersion = NotifyIconVersion4;
        if (!Shell_NotifyIcon(NimSetVersion, ref _data))
        {
            _data.uTimeoutOrVersion = NotifyIconVersion3;
            Shell_NotifyIcon(NimSetVersion, ref _data);
        }
        return true;
    }

    public void UpdateTip(string tooltip)
    {
        if (_disposed) return;
        _data.szTip = tooltip;
        if (Shell_NotifyIcon(NimModify, ref _data))
            _registered = true;
        else if (!TryRegisterIcon())
            _onUnavailable();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _registered = false;
        Shell_NotifyIcon(NimDelete, ref _data);
        RemoveWindowSubclass(_hWnd, Marshal.GetFunctionPointerForDelegate(_subclassDelegate), new UIntPtr(1));
        if (_ownerHandle.IsAllocated)
        {
            _ownerHandle.Free();
        }
    }

    private IntPtr TrayWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (msg == WmQuotaResetNotification)
        {
            ShowPendingQuotaResetNotification();
            return IntPtr.Zero;
        }

        if (!_disposed && _taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            // Explorer discards notification icons when it recreates the taskbar.
            if (!TryRegisterIcon()) _onUnavailable();
            return DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        if (msg == WmClose)
        {
            var owner = GCHandle.FromIntPtr((nint)dwRefData);
            if (owner.Target is TrayCallbacks callbacks && callbacks.HideWindow())
            {
                return new IntPtr(1); // 阻止默认关闭：最小化到托盘。
            }

            return DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        if (msg == WmTrayIcon)
        {
            var owner = GCHandle.FromIntPtr((nint)dwRefData);
            if (owner.Target is TrayCallbacks callbacks)
            {
                var notification = (int)lParam;
                // With NOTIFYICON_VERSION_4, LOWORD(lParam) is the
                // notification code and HIWORD(lParam) is the icon ID. Older
                // versions pass the notification directly. The custom callback
                // message is a 32-bit value even in this 64-bit process.
                var packedNotification = unchecked((uint)lParam.ToInt64());
                var lowWordNotification = (int)(packedNotification & 0xFFFF);
                var highWordNotification = (int)(packedNotification >> 16);
                var isKnownNotification = notification is WmLButtonDown or WmLButtonUp or WmLButtonDoubleClick or WmRButtonUp or WmMButtonUp or NinSelect or NinKeySelect or WmContextMenu;
                if (!isKnownNotification && highWordNotification == _data.uID)
                {
                    notification = lowWordNotification;
                }

                switch (notification)
                {
                    case WmLButtonDown:
                    case WmLButtonUp:
                    case WmLButtonDoubleClick:
                    case NinSelect:
                    case NinKeySelect:
                        OpenOnce(callbacks);
                        break;
                    case WmRButtonUp:
                    case WmContextMenu:
                        ShowContextMenu(callbacks);
                        break;
                }
            }

            return IntPtr.Zero;
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private void OpenOnce(TrayCallbacks callbacks)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastOpenTick) < 250)
        {
            return;
        }

        Interlocked.Exchange(ref _lastOpenTick, now);
        callbacks.OnOpen();
    }

    private void ShowContextMenu(TrayCallbacks callbacks)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            // 精简菜单：打开 / 启动·停止（按当前状态动态显示）/ 退出。
            // 状态文本已从菜单移除——托盘 tooltip 已实时反映 Gateway 状态。
            AppendMenu(menu, MfString, CmdOpen, "打开");
            AppendMenu(menu, MfString, CmdOpenInspiration, "外置侧边栏");
            AppendMenu(menu, MfString, CmdToggleGateway, callbacks.IsGatewayRunning() ? "停止 Gateway" : "启动 Gateway");
            AppendMenu(menu, MfSeparator, 0, string.Empty);
            AppendMenu(menu, MfString, CmdExit, "退出");

            var point = new POINT();
            GetCursorPos(ref point);
            SetForegroundWindow(_hWnd);
            var command = TrackPopupMenu(menu, TpmReturnCmd, point.X, point.Y, 0, _hWnd, IntPtr.Zero);
            switch (command)
            {
                case CmdOpen:
                    callbacks.OnOpen();
                    break;
                case CmdOpenInspiration:
                    callbacks.OnInspiration();
                    break;
                case CmdToggleGateway:
                    if (callbacks.IsGatewayRunning())
                    {
                        _ = callbacks.StopGateway();
                    }
                    else
                    {
                        _ = callbacks.StartGateway();
                    }

                    break;
                case CmdExit:
                    callbacks.OnExit();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private sealed class TrayCallbacks(Action onOpen, Action onInspiration, Action onExit, Func<bool> isGatewayRunning, Func<Task> startGateway, Func<Task> stopGateway, Func<bool> hideWindow)
    {
        public void OnOpen() => onOpen();
        public void OnInspiration() => onInspiration();
        public void OnExit() => onExit();
        public bool IsGatewayRunning() => isGatewayRunning();
        public Task StartGateway() => startGateway();
        public Task StopGateway() => stopGateway();
        public bool HideWindow() => hideWindow();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        // NOTIFYICONDATAW.szInfoTitle is WCHAR[64] (not WCHAR[256]).
        // An oversized struct can make Shell_NotifyIcon reject/alter the
        // callback registration, leaving the icon visible but not clickable.
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NotifyIconData lpData);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hWnd, IntPtr pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, IntPtr pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
