using System.Runtime.InteropServices;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.Logging;
using LLMGateway.Server.ProgressChecks;
using Microsoft.AspNetCore.Builder;

namespace LLMGateway.App;

// Start XAML on the original STA only when the user needs it. The listener,
// credential partitions and in-flight requests stay in the same host.
internal static class Program
{
    private static TrayIcon? _quotaResetTray;
    private static bool _quotaResetNotificationsEnabled;

    internal const string QuotaResetNotificationSettingKey = "CodexQuotaResetNotifications.Enabled";

    internal static bool QuotaResetNotificationsEnabled
    {
        get => Volatile.Read(ref _quotaResetNotificationsEnabled);
        set => Volatile.Write(ref _quotaResetNotificationsEnabled, value);
    }

    internal static bool ParseQuotaResetNotificationSetting(string? value) =>
        !bool.TryParse(value, out var enabled) || enabled;

    internal static void SetQuotaResetTray(TrayIcon? tray) => Volatile.Write(ref _quotaResetTray, tray);

    internal static void NotifyCodexQuotaReset(int windowCount)
    {
        if (QuotaResetNotificationsEnabled)
            Volatile.Read(ref _quotaResetTray)?.QueueQuotaResetNotification(windowCount);
    }

    [STAThread]
    private static void Main()
    {
        if (!GatewayUpdateClient.TryAcquireInstallLease(AppContext.BaseDirectory, out var lease))
        {
            Environment.ExitCode = 1;
            return;
        }
        using var installLease = lease;
        var args = Environment.GetCommandLineArgs();
        if (!AutoStartManager.IsSilentLaunch(args) ||
            args.Any(a => a.Equals("/installer-shutdown", StringComparison.OrdinalIgnoreCase)))
        {
            StartXaml(null);
            return;
        }

        using var session = new SilentSession();
        if (session.Run()) StartXaml(session);
    }

    private static void StartXaml(SilentSession? session)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        App? app = null;
        Microsoft.UI.Xaml.Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                    Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));
            app = new App(session);
        });
        app?.LaunchPendingUpdate();
    }
}

internal sealed class SilentSession : IDisposable
{
    private readonly ManualResetEvent _wake = new(false);
    private readonly object _gate = new();
    private Action? _activate;
    private Action? _exit;
    private bool _show;
    private bool _quit;
    internal bool Sidebar { get; private set; }
    internal bool StopRequested { get; private set; }
    internal SingleInstanceGuard Instance { get; } = new(e => App.WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, e));
    internal ProgressCheckController Checks { get; } = new();
    internal WebApplication? Host { get; private set; }
    internal int Port { get; private set; }

    internal bool Run()
    {
        if (!Instance.IsFirstInstance) return true;
        Instance.ActivateRequested += Open;
        Instance.InstallerExitRequested += Quit;
        try
        {
            var data = GatewayDataDirectories.Default;
            // Keep the existing bootstrap and synchronization paths for these cases.
            if (!File.Exists(data.GetFilePath("gateway.db")) || File.Exists(data.GetFilePath("default-local-key.pending")))
                return true;
            var repository = new SqliteGatewayConfigurationRepository(data);
            repository.InitializeAsync().GetAwaiter().GetResult();
            string? Setting(string key) => repository.GetAppSettingAsync(key).GetAwaiter().GetResult();
            if (string.Equals(Setting("CloseToTray"), "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Setting(Controls.WebDavSyncPanel.AutoSyncEnabledSettingKey), "true", StringComparison.OrdinalIgnoreCase))
                return true;
            Port = GatewayHost.ParsePort(Setting(GatewayHost.PortSettingKey));
            Program.QuotaResetNotificationsEnabled = Program.ParseQuotaResetNotificationSetting(
                Setting(Program.QuotaResetNotificationSettingKey));
            Host = GatewayHost.CreateHost(GatewayHost.BuildListenUrl(Port), data, progressChecks: Checks,
                notifyCodexQuotaReset: Program.NotifyCodexQuotaReset);
            var host = Host;
            try { Task.Run(() => host.StartAsync()).GetAwaiter().GetResult(); }
            catch
            {
                Host = null;
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }
            PumpTray();
        }
        catch (Exception error)
        {
            App.WriteDiagnosticLog(GatewayLogEvent.ApplicationFailure, error, nameof(SilentSession));
            Open();
        }

        lock (_gate) return !_quit;
    }

    internal void Attach(Action activate, Action exit)
    {
        lock (_gate)
        {
            _activate = activate;
            _exit = exit;
            Host = null;
            if (_quit) exit();
            else if (_show) activate();
        }
    }

    private void Open()
    {
        lock (_gate)
        {
            if (_activate is not null) { _activate(); return; }
            _show = true;
            _wake.Set();
        }
    }

    private void Quit()
    {
        lock (_gate)
        {
            if (_exit is not null) { _exit(); return; }
            _quit = true;
            _wake.Set();
        }
    }

    private void PumpTray()
    {
        var window = CreateWindowExW(0, "STATIC", "LLM Gateway", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
        if (window == 0) throw new System.ComponentModel.Win32Exception();
        nint icon = 0;
        try
        {
            icon = App.ExtractAppIcon();
            using var tray = new TrayIcon(window, icon, "LLM Gateway — Running", Open,
                () => { Sidebar = true; _wake.Set(); }, Quit, () => true, () => Task.CompletedTask,
                () => { StopRequested = true; _wake.Set(); return Task.CompletedTask; },
                () => true, Open);
            Program.SetQuotaResetTray(tray);
            var handle = _wake.SafeWaitHandle.DangerousGetHandle();
            while (!_wake.WaitOne(0))
            {
                // QS_ALLINPUT and MWMO_INPUTAVAILABLE also handle messages seen by a nested menu.
                var result = MsgWaitForMultipleObjectsEx(1, ref handle, uint.MaxValue, 0x04ff, 4);
                if (result == 0) break;
                if (result != 1) throw new System.ComponentModel.Win32Exception();
                while (PeekMessageW(out var message, 0, 0, 0, 1))
                {
                    if (message.Id == 0x0012) { Quit(); return; }
                    TranslateMessage(ref message);
                    DispatchMessageW(ref message);
                    if (_wake.WaitOne(0)) break;
                }
            }
        }
        finally
        {
            Program.SetQuotaResetTray(null);
            if (icon != 0) App.DestroyIcon(icon);
            DestroyWindow(window);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Host is { } host)
            {
                try { Task.Run(() => host.StopAsync(CancellationToken.None)).GetAwaiter().GetResult(); }
                finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
        }
        catch (Exception error) { App.WriteDiagnosticLog(GatewayLogEvent.BackendShutdownFailure, error); }
        finally
        {
            Instance.Dispose();
            _wake.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string type, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, ref nint handles, uint timeout, uint mask, uint flags);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message msg, nint window, uint first, uint last, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message msg);
}
